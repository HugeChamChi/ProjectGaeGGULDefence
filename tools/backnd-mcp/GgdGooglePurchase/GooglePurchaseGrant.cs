using System;
using System.Globalization;
using BACKND.Database;

namespace BackendFunction;

[Table("GooglePurchaseGrant", TableType.FlexibleTable, ClientAccess = false,
    ReadPermissions = new TablePermission[0], WritePermissions = new TablePermission[0])]
public class GooglePurchaseGrant : BaseModel
{
    [PrimaryKey, Column]
    public string ReceiptId { get; set; }
    [Column]
    public string OrderHash { get; set; }
    [Column]
    public string Owner { get; set; }
    [Column]
    public string Environment { get; set; }
    [Column]
    public string ProductId { get; set; }
    [Column]
    public long Diamond { get; set; }
    [Column]
    public long Gold { get; set; }
    [Column]
    public long Essence { get; set; }
    [Column]
    public string Period { get; set; }
    [Column]
    public string GrantedAt { get; set; }
    [Column]
    public string OperationKey { get; set; }

    internal static GooglePurchaseGrant Create(GooglePurchaseVerification verification)
    {
        DateTime now = DateTime.UtcNow;
        DateTime day = now.AddHours(4).Date;
        DateTime monday = day.AddDays(-((int)day.DayOfWeek + 6) % 7);
        return new GooglePurchaseGrant
        {
            ReceiptId = verification.ReceiptId, OrderHash = verification.OrderHash, Owner = verification.Owner,
            Environment = verification.Environment, ProductId = verification.ProductId, Diamond = verification.Diamond,
            Gold = verification.Gold, Essence = verification.Essence, GrantedAt = now.ToString("O", CultureInfo.InvariantCulture),
            OperationKey = EconomyService.HashParts("google_purchase", verification.ReceiptId),
            Period = verification.ProductId.StartsWith("package_", StringComparison.Ordinal)
                ? monday.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : ""
        };
    }

    internal bool Matches(GoogleReceipt receipt, string owner, string environment) =>
        ReceiptId == receipt.Id && OrderHash == receipt.OrderHash && ProductId == receipt.ProductId
        && Owner == owner && Environment == environment;
}
