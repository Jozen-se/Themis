using Themis.Kernel.Contracts.Identity;

namespace Themis.Modules.Purchasing.Contracts;

/// <summary>
/// The permissions of the Purchasing module (S5-17, D-90): company scope and Normal. No shipped role holds one (D-78); an administrator
/// grants them with ROLE.SET_PERMISSIONS. No conflict pair yet: the one of RELEASE needs
/// GOODS_RECEIPT.POST (milestone 3 step 6).
/// </summary>
public static class PurchasingPermissions
{
    public const string PurchaseOrderCreate = "PURCHASE_ORDER.CREATE";
    public const string PurchaseOrderUpdate = "PURCHASE_ORDER.UPDATE";
    public const string PurchaseOrderRelease = "PURCHASE_ORDER.RELEASE";
    public const string PurchaseOrderReopen = "PURCHASE_ORDER.REOPEN";
    public const string PurchaseOrderCancel = "PURCHASE_ORDER.CANCEL";
    public const string PurchaseOrderRead = "PURCHASE_ORDER.READ";

    public static ModulePermissions All { get; } = new(
        [
            new(PurchaseOrderCreate, PermissionRiskLevel.Normal),
            new(PurchaseOrderUpdate, PermissionRiskLevel.Normal),
            new(PurchaseOrderRelease, PermissionRiskLevel.Normal),
            new(PurchaseOrderReopen, PermissionRiskLevel.Normal),
            new(PurchaseOrderCancel, PermissionRiskLevel.Normal),
            new(PurchaseOrderRead, PermissionRiskLevel.Normal),
        ],
        []);
}
