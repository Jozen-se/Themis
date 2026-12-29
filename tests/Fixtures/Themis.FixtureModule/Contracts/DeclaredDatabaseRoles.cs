using Themis.FixtureModule.Contracts;
using Themis.Kernel.Contracts.Persistence;

// R-DB-01, RR-33: as a real module declares it. The only place where the module names the kernel role.
[assembly: DatabaseRoles("themis_kernel", FixtureContracts.RoleName)]
