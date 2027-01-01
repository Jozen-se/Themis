using Themis.Kernel.Contracts.Identity;
using Themis.Kernel.Identity;

namespace Themis.Integration.Tests.Identity;

/// <summary>The permissions of an installation: the kernel's with those of every module the migrator names (S5-17, D-90).</summary>
internal static class InstalledPermissions
{
    public static PermissionCatalogue Catalogue { get; } = new(PermissionCatalog.Definition, Themis.Migrator.Program.ModulePermissionLists);
}
