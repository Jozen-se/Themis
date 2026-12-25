using Themis.Kernel.Primitives;

namespace Themis.Kernel.Contracts.Commands;

/// <summary>The checks every operator command shares (D-78): the operator name, 1 to 200 characters, and the reason, 1 to 500; 400, never stored (RR-51).</summary>
internal static class OperatorCommandValidation
{
    public const int OperatorNameMaxLength = 200;
    public const int ReasonMaxLength = 500;

    public static IEnumerable<Error> Validate(IOperatorCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        return Text(command.OperatorName, "operator_name", "operatorName", "The operator name", OperatorNameMaxLength)
            .Concat(Text(command.Reason, "reason", "reason", "The reason", ReasonMaxLength));
    }

    private static IEnumerable<Error> Text(string? value, string code, string field, string what, int maxLength)
    {
        Dictionary<string, string> details = new(StringComparer.Ordinal) { ["field"] = field };
        if (string.IsNullOrWhiteSpace(value))
        {
            yield return Error.Validation($"{code}_required", $"{what} is required.", details: details);
        }
        else if (value.Trim().Length > maxLength)
        {
            yield return Error.Validation($"{code}_too_long", $"{what} holds at most {maxLength} characters.", details: details);
        }
    }
}
