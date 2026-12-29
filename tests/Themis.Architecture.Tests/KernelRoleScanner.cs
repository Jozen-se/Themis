using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;

namespace Themis.Architecture.Tests;

/// <summary>
/// RR-33, R-DB-01, I-14: where a compiled assembly names the kernel's database role. It reads the metadata, so a comment does not
/// count and the spelling in the source does not matter: every string literal in code, every constant, every custom attribute
/// argument that holds the name, and every reference to DatabaseRole.Kernel. One place is exempt: an argument of the
/// DatabaseRoles attribute, which is the declaration itself. Known limits, which the scan does not see: a name put together at run
/// time; a UTF-8 literal ("..."u8), whose bytes are field data and no string in the metadata; and the role read from
/// IUnitOfWork.CurrentRole after one of the two lock methods, which leave the connection as the kernel role.
/// </summary>
internal static class KernelRoleScanner
{
    private const string RoleName = "themis_kernel";
    private const string ContractsNamespace = "Themis.Kernel.Contracts.Persistence";

    public static IReadOnlyList<string> Scan(string path)
    {
        using PEReader pe = new(File.OpenRead(path));
        MetadataReader reader = pe.GetMetadataReader();
        List<string> uses = [];

        for (UserStringHandle handle = MetadataTokens.UserStringHandle(1); !handle.IsNil; handle = reader.GetNextHandle(handle))
        {
            if (Holds(reader.GetUserString(handle)))
            {
                uses.Add($"string \"{reader.GetUserString(handle)}\"");
            }
        }

        for (int row = 1; row <= reader.GetTableRowCount(TableIndex.Constant); row++)
        {
            Constant constant = reader.GetConstant(MetadataTokens.ConstantHandle(row));
            if (constant.TypeCode == ConstantTypeCode.String && Holds(Encoding.Unicode.GetString(reader.GetBlobBytes(constant.Value))))
            {
                uses.Add("constant");
            }
        }

        foreach (CustomAttributeHandle handle in reader.CustomAttributes)
        {
            CustomAttribute attribute = reader.GetCustomAttribute(handle);
            if (Holds(Encoding.UTF8.GetString(reader.GetBlobBytes(attribute.Value))) && AttributeType(reader, attribute) != $"{ContractsNamespace}.DatabaseRolesAttribute")
            {
                uses.Add($"argument of {AttributeType(reader, attribute)}");
            }
        }

        foreach (MemberReferenceHandle handle in reader.MemberReferences)
        {
            MemberReference member = reader.GetMemberReference(handle);
            if (member.Parent.Kind == HandleKind.TypeReference && reader.GetString(member.Name) == "get_Kernel" && Name(reader, member.Parent) == $"{ContractsNamespace}.DatabaseRole")
            {
                uses.Add("DatabaseRole.Kernel");
            }
        }

        return uses;
    }

    private static bool Holds(string text) => text.Contains(RoleName, StringComparison.OrdinalIgnoreCase);

    private static string AttributeType(MetadataReader reader, CustomAttribute attribute) => attribute.Constructor.Kind == HandleKind.MemberReference
        ? Name(reader, reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor).Parent)
        : Name(reader, reader.GetMethodDefinition((MethodDefinitionHandle)attribute.Constructor).GetDeclaringType());

    private static string Name(MetadataReader reader, EntityHandle type)
    {
        switch (type.Kind)
        {
            case HandleKind.TypeReference:
                TypeReference reference = reader.GetTypeReference((TypeReferenceHandle)type);
                return $"{reader.GetString(reference.Namespace)}.{reader.GetString(reference.Name)}";
            case HandleKind.TypeDefinition:
                TypeDefinition definition = reader.GetTypeDefinition((TypeDefinitionHandle)type);
                return $"{reader.GetString(definition.Namespace)}.{reader.GetString(definition.Name)}";
            default:
                return type.Kind.ToString();
        }
    }
}
