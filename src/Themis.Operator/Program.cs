using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Identity;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Documents;
using Themis.Kernel.Identity;
using Themis.Kernel.MasterData;
using Themis.Kernel.Organisation;
using Themis.Kernel.Persistence;
using Themis.Kernel.Pipeline;
using Themis.Kernel.Pipeline.Json;
using Themis.Kernel.Posting;
using Themis.Kernel.Settings;
using Themis.Modules.Purchasing.Contracts;

[assembly: System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1716:Identifiers should not match keywords", Scope = "namespace", Target = "~N:Themis.Operator", Justification = "The step 13 brief names the project Themis.Operator (P13-1); no other language consumes it.")]

namespace Themis.Operator;

/// <summary>
/// The operator tool (milestone 2 step 13; D-78, P13-1): <c>bootstrap &lt;file&gt;</c>, <c>suspend</c>, <c>resume</c> and
/// <c>grant-access-administrator &lt;external subject&gt; &lt;company code&gt;</c>, each with <c>--operator-name</c> and
/// <c>--reason</c>. One run dispatches one operator command through the kernel's pipeline, in one transaction, under an
/// Idempotency-Key generated for the run, and prints the answer: the result as JSON on standard output, or a refusal's problem
/// details (R-API-03) on standard error. It connects as themis_app with the connection string of the environment variable
/// <c>ConnectionStrings__Themis</c>, the one Themis.Host reads; it takes no password as an argument and never migrates.
/// Exit codes: 0 done, 1 usage error or unreadable bootstrap file, 2 connected as another role, 3 database unreachable,
/// 4 the command was refused, 8 PostgreSQL refused a statement.
/// </summary>
public static class Program
{
    private const string ConnectionVariable = "ConnectionStrings__Themis";
    private const string RequiredRole = "themis_app";
    private const string OperatorNameOption = "--operator-name";
    private const string ReasonOption = "--reason";
    private const string Usage =
        """
        Usage: themis-operator bootstrap <file> --operator-name "<name>" --reason "<reason>"
               themis-operator suspend --operator-name "<name>" --reason "<reason>"
               themis-operator resume --operator-name "<name>" --reason "<reason>"
               themis-operator grant-access-administrator <external subject> <company code> --operator-name "<name>" --reason "<reason>"
        The connection string comes from the environment variable ConnectionStrings__Themis and names the role themis_app.
        """;

    public static Task<int> Main(string[] args) => RunAsync(args, Environment.GetEnvironmentVariable(ConnectionVariable), Console.Out, Console.Error, CancellationToken.None);

    /// <summary>One run with an explicit connection string and writers; the tests call it in process.</summary>
    public static async Task<int> RunAsync(string[] args, string? connectionString, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        if (string.IsNullOrWhiteSpace(connectionString) || Parse(args) is not { } invocation)
        {
            await error.WriteLineAsync(Usage);
            return 1;
        }

        try
        {
            await using (NpgsqlConnection connection = new(connectionString))
            {
                await connection.OpenAsync(cancellationToken);
                await using NpgsqlCommand whoAmI = new("SELECT session_user", connection);
                string? role = (string?)await whoAmI.ExecuteScalarAsync(cancellationToken);
                if (!string.Equals(role, RequiredRole, StringComparison.Ordinal))
                {
                    await error.WriteLineAsync($"Connected as '{role}'. The operator tool runs only as '{RequiredRole}' (D-41, D-78).");
                    return 2;
                }
            }

            await using ServiceProvider services = Compose(connectionString);
            await using AsyncServiceScope scope = services.CreateAsyncScope();
            CommandResponse response = await invocation(scope.ServiceProvider.GetRequiredService<ICommandDispatcher>(), cancellationToken);
            await (response.IsSuccess ? output : error).WriteLineAsync(response.Body);
            return response.IsSuccess ? 0 : 4;
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            await error.WriteLineAsync($"The input cannot be read: {(exception is JsonException json ? EnumNameRefusal.Describe(json) : exception.Message)}");
            return 1;
        }
        catch (PostgresException exception)
        {
            await error.WriteLineAsync($"PostgreSQL error {exception.SqlState}: {exception.MessageText}");
            return 8;
        }
        catch (NpgsqlException exception)
        {
            await error.WriteLineAsync($"PostgreSQL is not reachable: {exception.Message}");
            return 3;
        }
    }

    /// <summary>The kernel's composition root without HTTP; AddKernelOperator() is what lets the dispatcher run an operator command (D-78).</summary>
    private static ServiceProvider Compose(string connectionString)
    {
        ServiceCollection services = new();
        // Log lines go to standard error, so standard output holds the result alone.
        services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Warning).AddConsole(console => console.LogToStandardErrorThreshold = LogLevel.Trace));
        services.AddSingleton(TimeProvider.System);
        services.AddKernelPersistence(connectionString);
        services.AddKernelPipeline();
        services.AddKernelAccessControl();
        services.AddKernelOperator();
        services.AddKernelOrganisation();
        services.AddKernelSettings();
        services.AddKernelMasterData();
        services.AddKernelPosting();
        services.AddKernelDocuments();
        // S5-17 (D-90): the permissions of each module, as the host registers them, so that both judge a role by the same catalogue.
        services.AddSingleton(PurchasingPermissions.All);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    /// <summary>The command the arguments ask for, or null when they fit no usage line. A missing name or reason is the command's own refusal (400).</summary>
    private static Func<ICommandDispatcher, CancellationToken, Task<CommandResponse>>? Parse(string[] args)
    {
        List<string> words = [];
        JsonObject members = [];
        for (int i = 0; i < args.Length; i++)
        {
            string? member = args[i] switch { OperatorNameOption => "operatorName", ReasonOption => "reason", _ => null };
            if (member is null)
            {
                if (args[i].StartsWith("--", StringComparison.Ordinal))
                {
                    return null;
                }

                words.Add(args[i]);
            }
            else if (i + 1 == args.Length || members.ContainsKey(member))
            {
                return null;
            }
            else
            {
                members[member] = args[++i];
            }
        }

        switch (words)
        {
            case ["bootstrap", string file]:
                return async (dispatcher, cancellationToken) => await DispatchAsync<BootstrapInstallation, BootstrapResult>(dispatcher, await ReadFileAsync(file, members, cancellationToken), cancellationToken);
            case ["suspend"]:
                return (dispatcher, cancellationToken) => DispatchAsync<SuspendInstallation, InstallationView>(dispatcher, members, cancellationToken);
            case ["resume"]:
                return (dispatcher, cancellationToken) => DispatchAsync<ResumeInstallation, InstallationView>(dispatcher, members, cancellationToken);
            case ["grant-access-administrator", string externalSubject, string companyCode]:
                members["externalSubject"] = externalSubject;
                members["companyCode"] = companyCode;
                return (dispatcher, cancellationToken) => DispatchAsync<RecoverAccessAdministrator, RoleAssignmentView>(dispatcher, members, cancellationToken);
            default:
                return null;
        }
    }

    /// <summary>The bootstrap file with the operator's name and reason, which come from the command line alone.</summary>
    private static async Task<JsonObject> ReadFileAsync(string path, JsonObject members, CancellationToken cancellationToken)
    {
        await using FileStream stream = File.OpenRead(path);
        JsonObject file = await RequestText.ReadObjectAsync(stream, cancellationToken);
        foreach (string member in new[] { "operatorName", "reason" })
        {
            if (file.Any(given => string.Equals(given.Key, member, StringComparison.OrdinalIgnoreCase)))
            {
                throw new JsonException($"The bootstrap file names '{member}'; the operator gives it on the command line.");
            }

            file[member] = members[member]?.DeepClone();
        }

        return file;
    }

    /// <summary>Binds the members with the API's JSON options, so a file is read as a request body is (D-37, D-77), and dispatches the command.</summary>
    private static Task<CommandResponse> DispatchAsync<TCommand, TResult>(ICommandDispatcher dispatcher, JsonObject members, CancellationToken cancellationToken)
        where TCommand : ICommand<TResult>
    {
        TCommand command = members.Deserialize<TCommand>(ThemisJson.Options) ?? throw new JsonException("The input is empty.");
        return dispatcher.DispatchAsync<TCommand, TResult>(command, new CommandEnvelope(IdempotencyKey.From($"operator-{Guid.NewGuid():N}")), cancellationToken);
    }
}
