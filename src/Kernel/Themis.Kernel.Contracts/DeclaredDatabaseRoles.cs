using Themis.Kernel.Contracts.Persistence;

// R-DB-01, RR-33: the kernel's commands and queries run statements as the kernel role only.
[assembly: DatabaseRoles("themis_kernel")]
