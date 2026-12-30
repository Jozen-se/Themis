using Themis.FixtureModule.Application;
using Themis.FixtureModule.Contracts;
using Themis.FixtureModule.Domain;
using Themis.Kernel.Contracts.Persistence;

namespace Themis.FixtureModule.Infrastructure;

/// <summary>Raw SQL on the command's unit of work, every statement as themis_fixture, on two tables with row-level security (D-79, R-DB-01).</summary>
internal sealed class SqlReceivingStore : IReceivingStore
{
    private const string Claims = FixtureContracts.SchemaName + ".receipt_claim";
    private const string OrderLines = FixtureContracts.SchemaName + ".order_line_receipt";

    private static readonly DatabaseRole Role = DatabaseRole.From(FixtureContracts.RoleName);

    public Task InsertClaimAsync(IUnitOfWork unitOfWork, ReceiptClaim claim, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(Role,
            $"INSERT INTO {Claims} (receipt_line_id, company_id, receipt_id, order_id, order_line_id, quantity) VALUES (@receiptLine, @company, @receipt, @order, @orderLine, @quantity)",
            Parameters(claim),
            cancellationToken);

    public Task<IReadOnlyList<ReceiptClaim>> ClaimsAsync(IUnitOfWork unitOfWork, Guid receiptId, CancellationToken cancellationToken) =>
        unitOfWork.QueryAsync(Role,
            $"SELECT receipt_line_id, company_id, receipt_id, order_id, order_line_id, quantity FROM {Claims} WHERE receipt_id = @receipt",
            new Dictionary<string, object?> { ["receipt"] = receiptId },
            reader => new ReceiptClaim(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetGuid(3), reader.GetGuid(4), reader.GetDecimal(5)),
            cancellationToken);

    public async Task<IReadOnlyDictionary<Guid, decimal>> ReceivedAsync(IUnitOfWork unitOfWork, Guid orderId, CancellationToken cancellationToken) =>
        (await unitOfWork.QueryAsync(Role,
            $"SELECT order_line_id, received FROM {OrderLines} WHERE order_id = @order",
            new Dictionary<string, object?> { ["order"] = orderId },
            reader => (Line: reader.GetGuid(0), Received: reader.GetDecimal(1)),
            cancellationToken)).ToDictionary(row => row.Line, row => row.Received);

    public async Task<ReceivedChange> ReceiveAsync(IUnitOfWork unitOfWork, ReceiptClaim claim, CancellationToken cancellationToken)
    {
        decimal after = (decimal)(await unitOfWork.ScalarAsync(Role,
            $"""
            INSERT INTO {OrderLines} AS l (order_line_id, company_id, order_id, received) VALUES (@orderLine, @company, @order, @quantity)
            ON CONFLICT (order_line_id) DO UPDATE SET received = l.received + excluded.received
            RETURNING received
            """,
            Parameters(claim),
            cancellationToken))!;
        return new ReceivedChange(claim.OrderLineId, after - claim.Quantity, after);
    }

    private static Dictionary<string, object?> Parameters(ReceiptClaim claim) => new()
    {
        ["receiptLine"] = claim.ReceiptLineId,
        ["company"] = claim.CompanyId,
        ["receipt"] = claim.ReceiptId,
        ["order"] = claim.OrderId,
        ["orderLine"] = claim.OrderLineId,
        ["quantity"] = claim.Quantity,
    };
}
