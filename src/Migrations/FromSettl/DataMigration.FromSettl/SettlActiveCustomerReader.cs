using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using DataMigration.SettlApi.Clients;

namespace DataMigration.FromSettl;

public sealed class SettlReadOptions
{
    /// <summary>Only these Settl customer numbers (skips the env-wide metering point scan). For testing.</summary>
    public IReadOnlyList<string> CustomerNumbers { get; init; } = [];

    /// <summary>Stop after this many customers. 0 = all.</summary>
    public int Limit { get; init; }

    public int Parallelism { get; init; } = 8;

    /// <summary>Rows of Settl's payment agreement export (no API endpoint for payment agreements).
    /// When given, each customer gets the agreements on its metering points and joint invoice numbers.</summary>
    public IReadOnlyList<SettlPaymentAgreement>? PaymentAgreements { get; init; }
}

/// <summary>One row of Settl's 'Payment Agreement' CSV export.</summary>
public sealed record SettlPaymentAgreement(
    string? MeteringPointIdentification,
    string? JointInvoiceNumber,
    string? ExternalCustomerNumber,
    string? PaymentMethod,
    string? PaymentAgreementNumber,
    string? AgreementType,
    string? LastUpdated);

/// <summary>What a read did: the selection rule, the reference date, counts and read errors by kind.</summary>
public sealed record SettlReadSummary(
    string Selection,
    DateOnly ReferenceDate,
    int Customers,
    int CustomersWithReadErrors,
    IReadOnlyDictionary<string, int> ReadErrorsBySection)
{
    /// <summary>Settl's reference lists as read for this run (price lists, product elements, segments,
    /// settlement schedules, price and grid areas), whole; a list Settl did not answer is null, with
    /// its error under <c>errors</c>. Saved with the snapshot.</summary>
    public JsonObject? Reference { get; init; }
}

/// <summary>
/// Reads every active Settl customer, one <see cref="SettlCustomerRead"/> at a time. Read-only: GET,
/// plus POST on a search endpoint that reads.
///
/// <para>Active = linked today to at least one electricity metering point that is in delivery.
/// The population comes from the market-v3 metering point list (electricity only, child metering
/// points skipped, <c>InDelivery</c> true), then the customer link at today's date; with a limit the
/// scan stops once enough customers are found. Per customer the same rule is checked again on each
/// linked metering point's own market data. Only those metering points are linked in the read:
/// customer, payer and contract links to anything else (moved-out, water, not in delivery) are left
/// out, and so are contracts with no active link. A link to an active metering point is kept when it
/// is open today or starts later; ended links are left out.</para>
///
/// <para>Per customer: customer (v2 + v3), metering point links, payers with their metering point
/// links, each electricity metering point (market, billing, delivery statuses, consumer national
/// ids, settlement groups, market price lists), contracts with their lines, price list associations,
/// settlement schedule and extra invoice lines. A failed read is recorded under <c>errors</c> on the
/// customer; the run continues. Names for the Settl ids the read carries are resolved once per run.</para>
///
/// <para>Each customer is handed on as soon as it is read, so a run of all customers never holds more
/// than the customers in flight.</para>
/// </summary>
public sealed class SettlActiveCustomerReader
{
    private const int LinkLookupBatchSize = 400;
    private const int PageSize = 500;

    private readonly ISettlRawReader _reader;
    private readonly ISettlMeteringPointClient _meteringPointClient;
    private readonly ISettlCustomerLinkLookup _linkLookup;
    private readonly ISettlCustomerClient _customerClient;
    private readonly Action<string> _log;
    private ReferenceNames _names = ReferenceNames.Empty;
    private JsonObject? _reference;

    // Market price lists are shared by many metering points (grid tariffs, TSO subscriptions), so each
    // is read once per run.
    private readonly ConcurrentDictionary<string, Lazy<Task<(JsonNode? Node, string? Error)>>> _marketPriceLists =
        new(StringComparer.OrdinalIgnoreCase);

    // A contract (product) is shared by many customers, so it and its lines are read once per run.
    private readonly ConcurrentDictionary<string, Lazy<Task<ContractDetail>>> _contractDetails =
        new(StringComparer.OrdinalIgnoreCase);

    // An owner customer (customer group) is shared by its members, so it is read once per run.
    private readonly ConcurrentDictionary<string, Lazy<Task<(JsonNode? Node, string? Error)>>> _ownerCustomers =
        new(StringComparer.OrdinalIgnoreCase);

    private sealed record ContractDetail(JsonNode? Contract, JsonArray Lines, string? ContractError, string? LinesError);

    public SettlActiveCustomerReader(
        ISettlRawReader reader,
        ISettlMeteringPointClient meteringPointClient,
        ISettlCustomerLinkLookup linkLookup,
        ISettlCustomerClient customerClient,
        Action<string>? log = null)
    {
        _reader = reader;
        _meteringPointClient = meteringPointClient;
        _linkLookup = linkLookup;
        _customerClient = customerClient;
        _log = log ?? Console.Error.WriteLine;
    }

    /// <summary>The Settl base URL the reads go to.</summary>
    public string BaseUrl => _reader.Settings.BaseUrl;

    public static string SelectionText(SettlReadOptions options) =>
        (options.CustomerNumbers.Count > 0
            ? "customer numbers given on the command line"
            : "customers linked today to an electricity metering point in delivery (market v3, children skipped)")
        + "; links to active metering points that have not ended are kept";

    /// <summary>
    /// Selects the customers, then reads each and hands it to <paramref name="onCustomer"/>. Calls to
    /// <paramref name="onCustomer"/> never overlap, so it may write to one stream. Returns null when the
    /// run cannot go on (selection or reference data failed, logged); otherwise the summary.
    /// </summary>
    public async Task<SettlReadSummary?> ReadAsync(SettlReadOptions options,
        Func<SettlCustomerRead, CancellationToken, Task> onCustomer, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var referenceDate = DateOnly.FromDateTime(DateTime.UtcNow);
        var customerIds = options.CustomerNumbers.Count > 0
            ? await ResolveCustomerNumbersAsync(options.CustomerNumbers, ct)
            : await SelectActiveCustomersAsync(options.Limit, ct);
        if (customerIds == null) return null;

        var (names, namesError) = await LoadReferenceNamesAsync(ct);
        if (names == null)
        {
            _log($"ERROR: reading Settl reference data failed: {namesError}");
            return null;
        }
        _names = names;

        var agreements = options.PaymentAgreements is { } rows ? new PaymentAgreementIndex(rows) : null;

        if (options.Limit > 0 && customerIds.Count > options.Limit)
            customerIds = customerIds.Take(options.Limit).ToList();
        _log($"Reading {customerIds.Count} customer(s) [selection: {sw.Elapsed:mm\\:ss}]");

        var done = 0;
        var withErrors = 0;
        var errorsBySection = new ConcurrentDictionary<string, int>();
        var handOn = new SemaphoreSlim(1, 1);
        sw.Restart();
        await Parallel.ForEachAsync(customerIds,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, options.Parallelism), CancellationToken = ct },
            async (customerId, token) =>
            {
                JsonObject customer;
                try
                {
                    customer = await ReadCustomerAsync(customerId, token);
                    if (agreements != null) customer["paymentAgreements"] = agreements.For(customer);
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    // Last line of defence: one customer that cannot be read is handed on with its
                    // error, the rest of the run goes on.
                    customer = new JsonObject
                    {
                        ["customerId"] = customerId.ToString(),
                        ["errors"] = new JsonArray(new JsonObject { ["section"] = "customer", ["error"] = $"{ex.GetType().Name}: {ex.Message}" }),
                    };
                }
                if (customer["errors"] is JsonArray { Count: > 0 } customerErrors)
                {
                    Interlocked.Increment(ref withErrors);
                    foreach (var section in customerErrors
                                 .Select(e => SectionKind(e?["section"]?.GetValue<string>()))
                                 .Distinct())
                        errorsBySection.AddOrUpdate(section, 1, (_, n) => n + 1);
                }

                await handOn.WaitAsync(token);
                try
                {
                    await onCustomer(new SettlCustomerRead(customer), token);
                    var n = ++done;
                    if (n % 50 == 0 || n == customerIds.Count)
                        _log($"  {n}/{customerIds.Count} customer(s) [{sw.Elapsed:hh\\:mm\\:ss}], {withErrors} with read errors");
                }
                finally
                {
                    handOn.Release();
                }
            });

        return new SettlReadSummary(SelectionText(options), referenceDate, done, withErrors,
            new SortedDictionary<string, int>(errorsBySection, StringComparer.Ordinal)) { Reference = _reference };
    }

    // "mp <guid> market" and "payer <guid>" collapse to one kind, so the summary stays short.
    private static string SectionKind(string? section)
    {
        if (string.IsNullOrEmpty(section)) return "?";
        var parts = section.Split(' ');
        return parts.Length >= 3 ? $"{parts[0]} {parts[2]}" : parts[0];
    }

    private async Task<List<Guid>?> ResolveCustomerNumbersAsync(IReadOnlyList<string> numbers, CancellationToken ct)
    {
        var ids = new List<Guid>();
        foreach (var number in numbers)
        {
            var (customer, error) = await _customerClient.SearchByCustomerNumberAsync(number, cancellationToken: ct);
            if (customer == null)
            {
                _log($"ERROR: customer {number} not found in Settl{(error != null ? $": {error}" : "")}");
                return null;
            }
            ids.Add(customer.Id);
        }
        return ids;
    }

    /// <summary>
    /// Customers linked today to an electricity metering point in delivery (market v3, children
    /// skipped). Pages through the metering points and looks up their customers page by page, so a
    /// <paramref name="limit"/> stops the scan as soon as enough customers are found.
    /// </summary>
    private async Task<List<Guid>?> SelectActiveCustomersAsync(int limit, CancellationToken ct)
    {
        _log(limit > 0
            ? $"Selecting the first {limit} customer(s) with an electricity metering point in delivery..."
            : "Selecting customers with an electricity metering point in delivery (market v3)...");

        var customers = new List<Guid>();
        var seenCustomers = new HashSet<Guid>();
        var today = DateTime.UtcNow.Date;
        int skip = 0, total = 0, scanned = 0, selected = 0, unlinked = 0;

        while (limit <= 0 || customers.Count < limit)
        {
            ct.ThrowIfCancellationRequested();
            var pageSkip = skip;
            var (items, count, err) = await RetryOnNetworkErrorAsync(
                () => _meteringPointClient.FindMeteringPointsAsync(PageSize, pageSkip, doCount: pageSkip == 0, ct), ct);
            if (err != null)
            {
                _log($"ERROR: Settl FindMeteringPoints failed at skip {skip}: {err}");
                return null;
            }
            if (skip == 0 && count > 0) total = count;
            if (items.Count == 0) break;
            scanned += items.Count;

            var inDelivery = items
                .Where(mp => mp.InDelivery == true
                             && (mp.ParentMeteringPoint?.Id is not { } parent || parent == Guid.Empty))
                .Select(mp => mp.Id)
                .ToList();
            selected += inDelivery.Count;

            foreach (var batch in inDelivery.Chunk(LinkLookupBatchSize))
            {
                var (entries, error) = await RetryOnNetworkErrorAsync(
                    () => _linkLookup.FindCustomersForMeteringPointsAsync(batch, today, ct), ct);
                if (error != null || entries == null)
                {
                    _log($"ERROR: customer link lookup failed: {error}");
                    return null;
                }
                var linked = new HashSet<Guid>();
                foreach (var entry in entries)
                {
                    if (entry.Customer is not { } customer) continue;
                    if (seenCustomers.Add(customer.Id)) customers.Add(customer.Id);
                    foreach (var mp in entry.MeteringPoints ?? []) linked.Add(mp.MeteringPointId);
                }
                unlinked += batch.Count(id => !linked.Contains(id));
            }

            Console.Error.Write($"\r  Scanned {scanned}{(total > 0 ? $"/{total}" : "")} metering point(s), {customers.Count} customer(s)");
            skip += PageSize;
            if (items.Count < PageSize || (total > 0 && skip >= total)) break;
        }
        Console.Error.WriteLine();

        if (limit > 0 && customers.Count > limit) customers = customers.Take(limit).ToList();
        _log($"  {selected} in delivery of {scanned} scanned; {customers.Count} customer(s); " +
             $"{unlinked} metering point(s) in delivery have no customer link today");
        return customers;
    }

    /// <summary>The selection scan's calls go through the typed clients, which throw on a dropped
    /// connection. Retry those a few times before giving up the run.</summary>
    private static async Task<T> RetryOnNetworkErrorAsync<T>(Func<Task<T>> call, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await call();
            }
            catch (Exception ex) when (attempt < 6 && !ct.IsCancellationRequested
                                       && ex is HttpRequestException or TaskCanceledException or IOException)
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)), ct);
            }
        }
    }

    /// <summary>
    /// True when a link (customer, payer or contract → metering point) points at one of the customer's
    /// active metering points and has not ended: open today, or starting later (an agreed contract or
    /// price change that takes effect after the read). Ended links are history and left out.
    /// Settl writes open-ended links as year 9999.
    /// </summary>
    private static bool IsActiveLink(JsonNode? link, DateTime today, HashSet<Guid> active) =>
        Guid.TryParse(link?["MeteringPointId"]?.GetValue<string>(), out var mpId)
        && active.Contains(mpId)
        && NotEnded(link, today);

    private static bool NotEnded(JsonNode? link, DateTime today) =>
        ParseDate(link?["End"]) is not { } end || end > today;

    private static bool IsOpen(JsonNode? link, DateTime today)
    {
        var start = ParseDate(link?["Start"]);
        var end = ParseDate(link?["End"]);
        return (start == null || start <= today) && (end == null || end > today);
    }

    /// <summary>In delivery and not a child, read from the metering point's own market data — the same
    /// two facts the scan filters the market list on.</summary>
    private static bool IsActiveMeteringPoint(JsonNode? market)
    {
        if (market?["DeliveryStatus"]?["InDelivery"]?.GetValue<bool>() != true) return false;
        var parent = market["Relation"]?["ParentMeteringPointId"]?.GetValue<string>();
        return !Guid.TryParse(parent, out var parentId) || parentId == Guid.Empty;
    }

    private static DateTime? ParseDate(JsonNode? node) =>
        node?.GetValue<string>() is { } s
        && DateTime.TryParse(s, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var d)
            ? d
            : null;

    private static JsonArray ActiveLinks(JsonArray links, DateTime today, HashSet<Guid> active) =>
        new(links.Where(l => IsActiveLink(l, today, active)).Select(l => l!.DeepClone()).ToArray());

    private async Task<ContractDetail> ReadContractAsync(string contractId, CancellationToken ct)
    {
        var billing = _reader.Settings.BillingBaseUrl;
        var (contract, contractError) = await _reader.GetAsync($"{billing}/api/v1/Contracts/{contractId}", ct);
        var (lines, linesError) = await _reader.GetAllItemsAsync($"{billing}/api/v1/Contracts/{contractId}/ContractLines", PageSize, ct);
        return new ContractDetail(contract, lines, contractError, linesError);
    }

    /// <summary>
    /// The market price lists on a metering point (grid tariffs, subscriptions, fees): each association
    /// as Settl returns it, with the price list itself under <c>marketPriceList</c>. Ended associations
    /// are left out, like ended links.
    /// </summary>
    private async Task<JsonArray> MarketPriceListsAsync(Guid mpId, ConcurrentBag<JsonObject> errors, CancellationToken ct)
    {
        var market = _reader.Settings.MarketBaseUrl;
        var section = $"mp {mpId} marketPriceLists";
        var (node, error) = await _reader.GetAsync($"{market}/api/v3/meteringPoints/{mpId}/marketPriceLists?Limit=1000", ct);
        if (error != null)
        {
            errors.Add(new JsonObject { ["section"] = section, ["error"] = error });
            return [];
        }
        // Settl documents a plain array; accept the paged wrapper too.
        var items = node as JsonArray ?? node?["Items"] as JsonArray ?? [];
        var today = DateTime.UtcNow.Date;
        var result = new JsonArray();
        foreach (var item in items)
        {
            if (item is not JsonObject association) continue;
            if (!NotEnded(association["MeteringPointMarketPriceListAssociation"], today)) continue;
            var copy = (JsonObject)association.DeepClone();
            var priceListId = association["MeteringPointMarketPriceListAssociation"]?["MarketPriceListId"]?.GetValue<string>()
                              ?? association["Id"]?.GetValue<string>();
            if (priceListId != null)
            {
                var (detail, detailError) = await _marketPriceLists.GetOrAdd(priceListId, id =>
                    new Lazy<Task<(JsonNode?, string?)>>(() => _reader.GetAsync($"{market}/api/v2/marketPriceLists/{id}", ct))).Value;
                if (detailError != null)
                    errors.Add(new JsonObject { ["section"] = $"marketPriceList {priceListId}", ["error"] = detailError });
                copy["marketPriceList"] = detail?.DeepClone();
            }
            result.Add(copy);
        }
        return result;
    }

    /// <summary>
    /// Payment agreements from the Settl CSV, by metering point identification and by joint invoice
    /// number. A row with a metering point belongs to that point; a row without one belongs to the
    /// joint invoice number it names.
    /// </summary>
    private sealed class PaymentAgreementIndex(IReadOnlyList<SettlPaymentAgreement> rows)
    {
        private readonly ILookup<string, SettlPaymentAgreement> _byMeteringPoint = rows
            .Where(r => r.MeteringPointIdentification != null)
            .ToLookup(r => r.MeteringPointIdentification!, StringComparer.Ordinal);
        private readonly ILookup<string, SettlPaymentAgreement> _byJointInvoice = rows
            .Where(r => r.MeteringPointIdentification == null && !string.IsNullOrEmpty(r.JointInvoiceNumber))
            .ToLookup(r => r.JointInvoiceNumber!, StringComparer.Ordinal);

        public JsonArray For(JsonObject customer)
        {
            var points = new HashSet<string>(StringComparer.Ordinal);
            var jointInvoices = new HashSet<string>(StringComparer.Ordinal);
            foreach (var mp in customer["meteringPoints"] as JsonArray ?? [])
            {
                if ((mp?["billing"]?["MeteringPointIdentification"] ?? mp?["market"]?["Identification"]?["MeteringPointIdentification"])
                    ?.GetValue<string>() is { Length: > 0 } identification)
                    points.Add(identification);
                if (mp?["billing"]?["BillingConfiguration"]?["JointInvoiceNumber"]?.GetValue<string>() is { Length: > 0 } joint)
                    jointInvoices.Add(joint);
            }
            var result = new JsonArray();
            foreach (var row in points.Order().SelectMany(p => _byMeteringPoint[p])
                         .Concat(jointInvoices.Order().SelectMany(j => _byJointInvoice[j])))
                result.Add(new JsonObject
                {
                    ["MeteringPointIdentification"] = row.MeteringPointIdentification,
                    ["JointInvoiceNumber"] = string.IsNullOrEmpty(row.JointInvoiceNumber) ? null : row.JointInvoiceNumber,
                    ["ExternalCustomerNumber"] = row.ExternalCustomerNumber,
                    ["PaymentMethod"] = row.PaymentMethod,
                    ["PaymentAgreementNumber"] = row.PaymentAgreementNumber,
                    ["AgreementType"] = row.AgreementType,
                    ["LastUpdated"] = row.LastUpdated,
                });
            return result;
        }
    }

    /// <summary>
    /// Names for the Settl ids the read carries (price area, grid area, customer segment, price list,
    /// product element), read once per run. They are written next to the Settl response under
    /// <c>names</c>, so the read maps without Settl. Any read that fails fails the run.
    /// </summary>
    private async Task<(ReferenceNames? Names, string? Error)> LoadReferenceNamesAsync(CancellationToken ct)
    {
        var billing = _reader.Settings.BillingBaseUrl;
        var tenant = _reader.Settings.MarketTenantBaseUrl;

        var (priceLists, e1) = await _reader.GetAllItemsAsync($"{billing}/api/v1/priceLists?CountryCode=DK", PageSize, ct);
        if (e1 != null) return (null, $"price lists: {e1}");
        var (elements, e2) = await _reader.GetAllItemsAsync($"{billing}/api/v1/productElements?CountryCode=DK", PageSize, ct);
        if (e2 != null) return (null, $"product elements: {e2}");
        // The segment list may be missing on a gateway (404). Then the run goes on and every
        // customerSegment is null.
        var (segments, e3) = await _reader.GetAsync($"{billing}/api/v1/customerSegments", ct);
        if (e3 != null)
        {
            _log($"WARNING: customer segment names not read from Settl (a name table may fill them in): {e3}");
            segments = null;
        }
        // The customer's settlement schedule (billing frequency) is named from this list. Like the
        // segment list it may be missing on a gateway; then the run goes on without schedules.
        var (schedules, e7) = await _reader.GetAsync($"{billing}/api/v1/settlementSchedules", ct);
        if (e7 != null)
        {
            _log($"WARNING: settlement schedules not read from Settl (a name table may fill them in): {e7}");
            schedules = null;
        }
        var (areas, e4) = await _reader.GetAllItemsAsync($"{tenant}/v1/market-balance-areas", 100, ct);
        if (e4 != null) return (null, $"price areas: {e4}");
        var (gridList, e5) = await _reader.GetAllItemsAsync($"{tenant}/v1/metering-grid-areas", 100, ct);
        if (e5 != null) return (null, $"grid areas: {e5}");

        // The grid area list carries only ids; the code is on each area's own record.
        var grid = new Dictionary<Guid, string>();
        var gridDetails = new JsonArray();
        foreach (var item in gridList)
        {
            if (!Guid.TryParse(item?["Id"]?.GetValue<string>(), out var id)) continue;
            var (detail, e6) = await _reader.GetAsync($"{tenant}/v1/metering-grid-areas/{id}", ct);
            if (e6 != null) return (null, $"grid area {id}: {e6}");
            if (detail?["MeteringGridAreaIdentification"]?.GetValue<string>() is { } code) grid[id] = code;
            gridDetails.Add(detail?.DeepClone());
        }

        // Kept whole for the snapshot, so later rules can use fields the names above leave out.
        _reference = new JsonObject
        {
            ["priceLists"] = priceLists.DeepClone(),
            ["productElements"] = elements.DeepClone(),
            ["customerSegments"] = segments?.DeepClone(),
            ["settlementSchedules"] = schedules?.DeepClone(),
            ["marketBalanceAreas"] = areas.DeepClone(),
            ["meteringGridAreas"] = gridDetails,
            ["errors"] = new JsonObject
            {
                ["customerSegments"] = e3,
                ["settlementSchedules"] = e7,
            },
        };

        return (new ReferenceNames(
            PriceAreas: ByIdOf(areas, "Name"),
            GridAreas: grid,
            CustomerSegments: ByIdOf(segments as JsonArray ?? [], "Name"),
            PriceLists: ByIdOf(priceLists, "PriceListIdentifier"),
            ProductElements: ByIdOf(elements, "ProductElementCode"),
            SettlementSchedules: schedules is JsonArray scheduleList ? ByIdObjects(scheduleList) : null), null);
    }

    private static Dictionary<Guid, JsonObject> ByIdObjects(JsonArray items)
    {
        var result = new Dictionary<Guid, JsonObject>();
        foreach (var item in items)
            if (item is JsonObject o && Guid.TryParse((string?)o["Id"], out var id))
                result[id] = o;
        return result;
    }

    private static Dictionary<Guid, string> ByIdOf(JsonArray items, string field)
    {
        var result = new Dictionary<Guid, string>();
        foreach (var item in items)
            if (Guid.TryParse(item?["Id"]?.GetValue<string>(), out var id)
                && item?[field] is JsonValue v && v.GetValueKind() == JsonValueKind.String)
                result[id] = v.GetValue<string>();
        return result;
    }

    private sealed record ReferenceNames(
        Dictionary<Guid, string> PriceAreas,
        Dictionary<Guid, string> GridAreas,
        Dictionary<Guid, string> CustomerSegments,
        Dictionary<Guid, string> PriceLists,
        Dictionary<Guid, string> ProductElements,
        Dictionary<Guid, JsonObject>? SettlementSchedules)
    {
        public static readonly ReferenceNames Empty = new([], [], [], [], [], null);

        /// <summary>The name for a Settl id, or null when the id is absent or unknown.</summary>
        public string? Name(Dictionary<Guid, string> names, JsonNode? id) =>
            id is JsonValue v && v.GetValueKind() == JsonValueKind.String
            && Guid.TryParse(v.GetValue<string>(), out var guid)
            && names.TryGetValue(guid, out var name) ? name : null;
    }

    private async Task<JsonObject> ReadCustomerAsync(Guid customerId, CancellationToken ct)
    {
        var billing = _reader.Settings.BillingBaseUrl;
        var market = _reader.Settings.MarketBaseUrl;
        var errors = new ConcurrentBag<JsonObject>();

        async Task<JsonNode?> Get(string section, string url)
        {
            var (node, error) = await _reader.GetAsync(url, ct);
            if (error != null) errors.Add(new JsonObject { ["section"] = section, ["error"] = error });
            return node;
        }

        async Task<JsonArray> GetAll(string section, string url)
        {
            var (items, error) = await _reader.GetAllItemsAsync(url, PageSize, ct);
            if (error != null) errors.Add(new JsonObject { ["section"] = section, ["error"] = error });
            return items;
        }

        var customerV3 = await Get("customer", $"{billing}/api/v3/customers/{customerId}");
        var customerV2 = await Get("customerV2", $"{billing}/api/v2/customers/{customerId}");

        // The customer group: the owner customer Settl places this customer under (Organization).
        JsonNode? ownerCustomer = null;
        if (Guid.TryParse((string?)customerV3?["Owner"]?["OwnerId"], out var ownerId) && ownerId != Guid.Empty)
        {
            var (owner, ownerError) = await _ownerCustomers.GetOrAdd(ownerId.ToString(), id =>
                new Lazy<Task<(JsonNode?, string?)>>(() => _reader.GetAsync($"{billing}/api/v3/customers/{id}", ct))).Value;
            if (ownerError != null) errors.Add(new JsonObject { ["section"] = $"owner customer {ownerId}", ["error"] = ownerError });
            ownerCustomer = owner;
        }
        var today = DateTime.UtcNow.Date;
        var allLinks = await GetAll("meteringPointLinks", $"{billing}/api/v2/customers/{customerId}/meteringPoints");

        // Active = an electricity metering point the customer is linked to today that is in delivery
        // and not a child. Decided per metering point from its own market data, so no env-wide scan
        // is needed; every link list below is cut down to this set.
        var active = new HashSet<Guid>();
        var meteringPoints = new JsonArray();
        var candidates = allLinks
            .Where(l => string.Equals(l?["CommodityType"]?.GetValue<string>(), "Electricity", StringComparison.OrdinalIgnoreCase)
                        && IsOpen(l, today))
            .Select(l => Guid.TryParse(l?["MeteringPointId"]?.GetValue<string>(), out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty)
            .Distinct();
        foreach (var mpId in candidates)
        {
            var marketData = await Get($"mp {mpId} market", $"{market}/api/v3/meteringPoints/{mpId}");
            if (!IsActiveMeteringPoint(marketData)) continue;
            active.Add(mpId);
            meteringPoints.Add(new JsonObject
            {
                ["meteringPointId"] = mpId.ToString(),
                ["names"] = new JsonObject
                {
                    ["priceArea"] = _names.Name(_names.PriceAreas, marketData?["Grid"]?["MarketBalanceAreaId"]),
                    ["gridArea"] = _names.Name(_names.GridAreas, marketData?["Grid"]?["MeteringGridAreaId"]),
                },
                ["market"] = marketData,
                ["consumerNationalIds"] = await Get($"mp {mpId} consumerNationalIds",
                    $"{market}/api/v4/meteringPoints/{mpId}/nationalIdentificationNumber"),
                ["deliveryStatuses"] = await Get($"mp {mpId} deliveryStatuses",
                    $"{market}/api/v3/meteringPoints/{mpId}/deliveryStatuses"),
                ["billing"] = await Get($"mp {mpId} billing", $"{billing}/api/v1/meteringPoints/{mpId}"),
                ["settlementGroups"] = await GetAll($"mp {mpId} settlementGroups",
                    $"{billing}/api/v1/settlementGroups?MeteringPointId={mpId}"),
                ["marketPriceLists"] = await MarketPriceListsAsync(mpId, errors, ct),
            });
        }

        var mpLinks = ActiveLinks(allLinks, today, active);

        var payers = new JsonArray();
        foreach (var payerInfo in await GetAll("payers", $"{billing}/api/v1/Payers?CustomerId={customerId}&CountryCode=DK"))
        {
            var payerId = payerInfo?["Id"]?.GetValue<string>();
            if (payerId == null) continue;
            payers.Add(new JsonObject
            {
                ["payer"] = await Get($"payer {payerId}", $"{billing}/api/v1/Payers/{payerId}"),
                ["meteringPointLinks"] = ActiveLinks(await GetAll($"payer {payerId} meteringPointLinks",
                    $"{billing}/api/v1/Payers/{payerId}/MeteringPoints"), today, active),
            });
        }

        // A contract here is the contract on a metering point, so one left with no active metering
        // point is dropped.
        var contracts = new JsonArray();
        foreach (var contract in await GetAll("contracts",
                     $"{billing}/api/v1/contracts/customer/{customerId}/metering-point-contracts?CommodityTypes=Electricity"))
        {
            if (contract is not JsonObject c || c["MeteringPoints"] is not JsonArray contractMps) continue;
            var activeMps = ActiveLinks(contractMps, today, active);
            if (activeMps.Count == 0) continue;
            var copy = (JsonObject)c.DeepClone();
            copy["MeteringPoints"] = activeMps;
            if (c["Id"]?.GetValue<string>() is { } contractId)
            {
                var detail = await _contractDetails.GetOrAdd(contractId, id =>
                    new Lazy<Task<ContractDetail>>(() => ReadContractAsync(id, ct))).Value;
                if (detail.ContractError != null)
                    errors.Add(new JsonObject { ["section"] = $"contract {contractId}", ["error"] = detail.ContractError });
                if (detail.LinesError != null)
                    errors.Add(new JsonObject { ["section"] = $"contract {contractId} lines", ["error"] = detail.LinesError });
                copy["contract"] = detail.Contract?.DeepClone();
                copy["contractLines"] = new JsonArray([.. detail.Lines
                    .Where(l => NotEnded(l, today))
                    .Select(l => l!.DeepClone())]);
            }
            contracts.Add(copy);
        }

        var (priceLists, priceListError) = await _reader.PostSearchAsync(
            $"{billing}/api/v2/customers/{customerId}/pricelists/search", new { }, ct);
        if (priceListError != null) errors.Add(new JsonObject { ["section"] = "priceLists", ["error"] = priceListError });
        foreach (var association in priceLists?["CustomerPriceListAssociations"] as JsonArray ?? [])
        {
            if (association is not JsonObject a) continue;
            a["names"] = new JsonObject
            {
                ["priceList"] = _names.Name(_names.PriceLists, a["PriceListId"]),
                ["productElement"] = _names.Name(_names.ProductElements, a["ProductElementId"]),
                ["priceArea"] = _names.Name(_names.PriceAreas, a["MarketBalanceAreaId"]),
            };
        }
        // The customer's settlement schedule per commodity, read even when the schedule list is
        // missing: the id is kept, and a name table can name it (FromSettl's SettlNameTable).
        // 404 means the customer has none, or the gateway does not offer the route.
        var (scheduleNode, scheduleError) = await _reader.GetAsync($"{billing}/api/v1/settlementScheduleAssociations/{customerId}", ct);
        if (scheduleError != null && !scheduleError.StartsWith("HTTP 404", StringComparison.Ordinal))
            errors.Add(new JsonObject { ["section"] = "settlementScheduleAssociations", ["error"] = scheduleError });
        var scheduleAssociations = scheduleNode;

        JsonObject? electricitySchedule = null;
        if (_names.SettlementSchedules != null
            && Guid.TryParse((string?)scheduleAssociations?["ElectricitySettlementScheduleId"], out var scheduleId))
            _names.SettlementSchedules.TryGetValue(scheduleId, out electricitySchedule);

        var extraInvoiceLines = await GetAll("extraInvoiceLines",
            $"{billing}/api/v2/customers/{customerId}/extraInvoiceLines?countryCode=DK");

        return new JsonObject
        {
            ["customerId"] = customerId.ToString(),
            ["customerNumber"] = customerV3?["CustomerNumber"]?.DeepClone() ?? customerV2?["CustomerNumber"]?.DeepClone(),
            ["names"] = new JsonObject
            {
                ["customerSegment"] = _names.Name(_names.CustomerSegments, customerV3?["CustomerSegmentId"]),
                ["ownerCustomerNumber"] = (string?)ownerCustomer?["CustomerNumber"],
                ["electricitySettlementSchedule"] = (string?)electricitySchedule?["Name"],
            },
            // The whole schedule record: name, final settlement and on-account period types.
            ["electricitySettlementSchedule"] = electricitySchedule?.DeepClone(),
            ["customer"] = customerV3,
            ["customerV2"] = customerV2,
            ["ownerCustomer"] = ownerCustomer?.DeepClone(),
            ["settlementScheduleAssociations"] = scheduleAssociations,
            ["meteringPointLinks"] = mpLinks,
            ["payers"] = payers,
            ["meteringPoints"] = meteringPoints,
            ["contracts"] = contracts,
            ["priceLists"] = priceLists,
            ["extraInvoiceLines"] = extraInvoiceLines,
            ["errors"] = new JsonArray(errors.Select(e => (JsonNode)e).ToArray()),
        };
    }
}
