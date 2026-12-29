using Themis.Kernel.Contracts.Persistence;
using Themis.Modules.Purchasing.Contracts;

// R-DB-01, RR-33: the module's commands and queries run statements as the module's role and, through the pipeline and the
// kernel services they call, as the kernel role. The only place where the module names the kernel role.
[assembly: DatabaseRoles("themis_kernel", PurchasingContracts.RoleName)]
