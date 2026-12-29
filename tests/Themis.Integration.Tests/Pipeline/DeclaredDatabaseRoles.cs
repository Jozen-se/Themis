using Themis.FixtureModule.Contracts;
using Themis.Kernel.Contracts.Persistence;

// R-DB-01, RR-33: the roles of the test-only commands and queries this assembly holds.
[assembly: DatabaseRoles("themis_kernel", FixtureContracts.RoleName)]
