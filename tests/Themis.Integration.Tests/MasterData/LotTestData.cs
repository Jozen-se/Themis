using System.Globalization;
using Themis.Integration.Tests.Pipeline;

namespace Themis.Integration.Tests.MasterData;

/// <summary>What the lot tests share (milestone 2 step 12; D-76): lot-tracked items through ITEM.CREATE and lots through the LOT commands, as a client creates them.</summary>
internal sealed class LotTestData
{
    public const string Lots = "/v1/kernel/lots";

    private readonly PipelineTestHost _host;
    private readonly CancellationToken _ct;

    public LotTestData(PipelineTestHost host, CancellationToken cancellationToken)
    {
        _host = host;
        _ct = cancellationToken;
    }

    /// <summary>A Stocked item in SE01 with lot tracking Required.</summary>
    public async Task<Guid> ItemAsync(string number, string lotTracking = "Required")
    {
        CommandReply reply = await _host.PostAsync("/v1/kernel/items", new { companyId = LifecycleTestData.Se01, itemNumber = number, description = "Lot test item", itemType = "Stocked", baseUnit = "H87", lotTracking, itemPostingGroup = "TRADE_GOODS", taxClass = "Standard", costingMethod = "MovingAverage", salesAllowed = true, purchaseAllowed = true },
            "item-" + number, cancellationToken: _ct);
        Assert.True(reply.Status == 200, reply.Body);
        return reply.Json!["id"]!.GetValue<Guid>();
    }

    public Task<CommandReply> CreateAsync(Guid item, string? lotNumber, string key, string? heatNumber = null, string? supplierLotNumber = null, string? manufacturedOn = null, string? expiresOn = null, string? subject = null) =>
        _host.PostAsync(Lots, new { itemId = item, lotNumber, heatNumber, supplierLotNumber, manufacturedOn, expiresOn }, "lot-" + key, subject: subject, cancellationToken: _ct);

    /// <summary>A Released lot of the item at version 1.</summary>
    public async Task<Guid> LotAsync(Guid item, string lotNumber)
    {
        CommandReply reply = await CreateAsync(item, lotNumber, $"{item:N}-{lotNumber}");
        Assert.True(reply.Status == 200, reply.Body);
        return reply.Json!["id"]!.GetValue<Guid>();
    }

    public Task<CommandReply> UpdateAsync(Guid lot, long version, string key, string? heatNumber = null, string? supplierLotNumber = null, string? manufacturedOn = null, string? expiresOn = null, string? subject = null) =>
        _host.PostAsync($"{Lots}/{lot}/update", new { heatNumber, supplierLotNumber, manufacturedOn, expiresOn }, "lot-update-" + key, ifMatch: IfMatch(version), subject: subject, cancellationToken: _ct);

    /// <summary>LOT.BLOCK_LOT (block) or LOT.RELEASE_LOT (release).</summary>
    public Task<CommandReply> TransitionAsync(Guid lot, string verb, long version, string key, string? reason = "Failed the hardness test", string? subject = null) =>
        _host.PostAsync($"{Lots}/{lot}/{verb}", new { reason }, $"lot-{verb}-{key}", ifMatch: IfMatch(version), subject: subject, cancellationToken: _ct);

    /// <summary>What is on hand of a lot, or of the stock without one, in the default warehouse; 0 where no balance row exists.</summary>
    public async Task<decimal> OnHandAsync(Guid item, Guid? lot, string stockStatus = "Available") =>
        (decimal)(await _host.ScalarAsync("SELECT coalesce(sum(on_hand_base), 0) FROM kernel.stock_balance WHERE item_id = @item AND warehouse_id = @warehouse AND stock_status = @status AND lot_id IS NOT DISTINCT FROM @lot::uuid", _ct,
            ("item", item), ("warehouse", LifecycleTestData.DefaultWarehouse), ("status", stockStatus), ("lot", lot?.ToString() ?? (object)DBNull.Value)))!;

    private static string IfMatch(long version) => $"\"{version.ToString(CultureInfo.InvariantCulture)}\"";
}
