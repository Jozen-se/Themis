namespace Themis.Kernel.Documents;

/// <summary>
/// How far one transaction has come in the lock order of the document contract (R-LED-08, D-82, D-90): its own existing document, one source
/// document, the company, the party role, the item units, then the documents it creates, a number last, which a post and a reversal take too. Each place is taken at most once, and a
/// step back is a defect of the handler, found before a statement is sent.
/// </summary>
internal sealed class LockPlace
{
    private readonly HashSet<Guid> _created = [];
    private Place _place = Place.None;
    private Guid? _own;
    private Guid? _source;
    private Guid? _company;
    private Guid? _partyRole;
    private bool _sourceAccepted;

    private enum Place
    {
        None,
        Own,
        Source,
        Company,
        PartyRole,
        ItemUnits,
        Created,
        Number,
    }

    /// <summary>The command's own document: the first lock of all, or the one it already holds, which it may change until it creates or posts a document.</summary>
    public void LockOwn(Guid id)
    {
        if (_own == id && _place < Place.Created)
        {
            return;
        }

        Advance(Place.Own, $"its own document {id}");
        _own = id;
    }

    public void LockSource(Guid id)
    {
        if (_own == id)
        {
            throw OutOfOrder($"the source document {id}");
        }

        Advance(Place.Source, $"the source document {id}");
        _source = id;
    }

    /// <summary>The locked source is of the type asked for and has the claimed lines; a refused one keeps its place in the order and takes no system transition.</summary>
    public void AcceptSource() => _sourceAccepted = true;

    public void LockCompany(Guid id)
    {
        Advance(Place.Company, $"company {id}");
        _company = id;
    }

    /// <summary>The company the party role must be of: the one this transaction locked just before it.</summary>
    public Guid LockPartyRole(Guid id)
    {
        if (_company is not { } company)
        {
            throw new InvalidOperationException($"R-LED-08: a command locks the company before the party role; it asked for party role {id} without one.");
        }

        Advance(Place.PartyRole, $"party role {id}");
        _partyRole = id;
        return company;
    }

    public void LockItemUnits() => Advance(Place.ItemUnits, "item units");

    /// <summary>A document to create; more than one may be, until a number is taken. Where the company or the party role was locked, the document has that one: locks on others decide nothing for it.</summary>
    public void Create(Guid companyId, Guid? partyRoleId, bool numbered)
    {
        if (_place == Place.Number)
        {
            throw OutOfOrder("a document created after a number was taken");
        }

        if ((_company is { } company && company != companyId) || (_partyRole is { } role && role != partyRoleId))
        {
            throw new InvalidOperationException("A document is created for the company and the party role its command locked; it names others.");
        }

        _place = numbered ? Place.Number : Place.Created;
    }

    /// <summary>
    /// The post of the own document (D-91, S6-5): after the locks it needs, and the last place of the order, because the posting service takes the number series last. The
    /// company and the party role are the document's, so their status does not change before the posting commits.
    /// </summary>
    public void Post(Guid id, Guid companyId, Guid? partyRoleId, Guid? sourceId)
    {
        if (_own != id || _company != companyId || _partyRole != partyRoleId)
        {
            throw new InvalidOperationException($"R-LED-08: a command posts document {id} when it holds the document, its company and its party role.");
        }

        TakeLast(sourceId, $"the post of document {id}");
    }

    /// <summary>
    /// The reversal of the own document (D-91): the same last place. No party role is asked for, because a reversal is not refused for its status; the ledger rows that name
    /// it are held by their foreign key.
    /// </summary>
    public void Reverse(Guid id, Guid companyId, Guid? sourceId)
    {
        if (_own != id || _company != companyId)
        {
            throw new InvalidOperationException($"R-LED-08: a command reverses document {id} when it holds the document and its company.");
        }

        TakeLast(sourceId, $"the reversal of document {id}");
    }

    public void AddCreated(Guid id) => _created.Add(id);

    public void RequireSource(Guid id)
    {
        if (_source != id || !_sourceAccepted)
        {
            throw new InvalidOperationException($"Document {id} is not the source this transaction locked and accepted; only that one takes a system transition, a change by a post or a reversal, or a read of its links.");
        }
    }

    /// <summary>A document this transaction created or has as its own: the one it may store values for.</summary>
    public void RequireOwnOrCreated(Guid id)
    {
        if (_own != id && !_created.Contains(id))
        {
            throw new InvalidOperationException($"Document {id} is not one this transaction created or locked as its own.");
        }
    }

    /// <summary>A document this transaction created, or holds as its own or as its source: one whose lines it may link.</summary>
    public void RequireHeld(Guid id)
    {
        if (_source != id || !_sourceAccepted)
        {
            RequireOwnOrCreated(id);
        }
    }

    private void TakeLast(Guid? sourceId, string what)
    {
        if (sourceId is { } source)
        {
            RequireSource(source);
        }

        if (_place >= Place.Created)
        {
            throw OutOfOrder(what);
        }

        _place = Place.Number;
    }

    private void Advance(Place to, string what)
    {
        if (_place >= to)
        {
            throw OutOfOrder(what);
        }

        _place = to;
    }

    private static InvalidOperationException OutOfOrder(string what) =>
        new($"R-LED-08: a command locks its own existing document, then one source document, then the company, the party role and the item units, and then creates a document, or posts or reverses its own, a number last; it asked for {what} out of that order.");
}
