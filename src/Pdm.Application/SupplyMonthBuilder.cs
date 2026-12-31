namespace Upton.Pdm.Application;

// 汇总与下钻都从同一个原批次的贡献值读取。批数、判定笔数、按单位的实物量各自独立。
internal sealed class SupplyMonthBuilder(SupplyMonthQuery query, DateOnly month, DateOnly cutoff,
    bool directoryVisible, ProductionSupplierCatalog? catalog, IReadOnlyDictionary<Guid, ProductionSupplier> directory)
{
    private const string Unknown = "unlinked";
    private readonly Dictionary<Guid, string> categories = catalog?.Categories.ToDictionary(c => c.Id, c => c.Name) ?? [];
    private readonly Dictionary<string, string> projects = [], suppliers = [];
    private readonly Dictionary<string, ProductionScanUserOption> owners = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> labels = [];
    private readonly List<Batch> batches = [];
    private readonly Dictionary<DateOnly, List<Batch>> trend = Enumerable.Range(0, 12)
        .ToDictionary(i => month.AddMonths(i - 11), _ => new List<Batch>());

    private sealed record Hit(SupplyMonthEvent Event, string[] Metrics);
    private sealed class Batch(string project, string supplier, SupplyRow row, bool trace, string? review)
    {
        public string Project => project;
        public string Supplier => supplier;
        public SupplyRow Row => row;
        public bool CanTrace => trace;
        public string? Review => review;
        public DateOnly? Receipt;
        public DateOnly? Promise = row.Promise;
        public string IssueType = "未登记异常类型", Party = "责任方待核对";
        public readonly Dictionary<string, decimal> Counts = [], Quantities = [];
        public readonly List<Hit> Hits = [];
        public void Count(string key, bool condition)
        {
            if (condition) Counts[key] = 1;
        }
        public bool Matches(string key) => Counts.ContainsKey(key) || Quantities.ContainsKey(key);
    }

    private bool Selected(DateOnly? date) => date?.Year == month.Year && date.Value.Month == month.Month;
    private static void AddTo(Dictionary<string, decimal> values, string key, decimal amount) =>
        values[key] = values.GetValueOrDefault(key) + amount;

    public void Add(Guid projectId, SupplyRow row, bool trace, string? review)
    {
        var project = projectId.ToString();
        var supplier = directory.GetValueOrDefault(row.SupplierId ?? Guid.Empty);
        var id = supplier?.Id.ToString() ?? Unknown;
        var label = supplier is null ? "关联待核对" : directoryVisible ? $"{supplier.Code} · {supplier.Name}" : supplier.Name;
        var category = string.IsNullOrWhiteSpace(row.Log.Category) ? "未分类" : row.Log.Category;
        projects[project] = $"{row.Project} · {row.ProjectName}";
        suppliers[id] = label;
        labels.Add(category);
        if (row.Owner.Length > 0) owners[row.Owner] = new(row.Owner, row.OwnerName);
        if (directoryVisible && supplier is not null)
            foreach (var person in supplier.Collaborators) owners[person.Username] = person;
        var search = query.Search?.Trim();
        if (!string.IsNullOrEmpty(query.Project) && project != query.Project
            || !string.IsNullOrEmpty(query.Supplier) && id != query.Supplier
            || !string.IsNullOrEmpty(query.Category) && category != query.Category
            || query.Priority == "urgent" && !row.Urgent || query.Priority == "normal" && row.Urgent
            || !string.IsNullOrEmpty(query.Owner) && !(query.Owner == "@none" ? row.Owner.Length == 0 :
                string.Equals(query.Owner, row.Owner, StringComparison.OrdinalIgnoreCase) || directoryVisible &&
                    supplier?.Collaborators.Any(p => p.Username.Equals(query.Owner, StringComparison.OrdinalIgnoreCase)) == true)
            || !string.IsNullOrEmpty(search) && !$"{row.Project} {row.ProjectName} {row.Package} {row.Drawing} {row.Name} {row.MaterialCode} {row.LotId} {label} {row.Supplier}"
                .Contains(search, StringComparison.OrdinalIgnoreCase)) return;

        var batch = new Batch(project, id, row, trace, review);
        if (review is not null)
        {
            batch.Counts["review"] = 1;
            batches.Add(batch);
            return;
        }
        if (query.Metric is null)
        {
            foreach (var group in row.Events.Where(e => e.Kind == "ExternalDelivered")
                .GroupBy(e => new DateOnly(e.Date.Year, e.Date.Month, 1)))
                if (trend.TryGetValue(group.Key, out var points))
                {
                    var point = new Batch(project, id, row, trace, null);
                    point.Counts["deliveredBatches"] = 1;
                    point.Quantities["delivered"] = group.Sum(e => e.Quantity);
                    points.Add(point);
                }
        }
        var c = batch.Counts;
        var actual = month <= cutoff;
        var entries = row.Log.Entries;
        var receipt = SupplyDeliveryReport.FullReceiptEvent(row);
        var full = receipt?.Date;
        batch.Receipt = full;
        if (receipt?.OccurredAt is { } fullAt && entries.FirstOrDefault(e => e.Kind == "Promise" && e.At > fullAt) is { } later)
            batch.Promise = later.Before;
        var completed = Selected(full);
        batch.Count("projects", Selected(row.DrawingIssuedOn));
        batch.Count(row.Urgent ? "urgentProjects" : "normalProjects", Selected(row.DrawingIssuedOn));
        batch.Count("due", Selected(batch.Promise) && row.Quantity > 0 && (row.Active || full.HasValue));
        batch.Count("full", completed);
        batch.Count("originalSample", completed && row.Log.Original.HasValue);
        batch.Count("originalOnTime", completed && full <= row.Log.Original);
        batch.Count("latestSample", completed && batch.Promise.HasValue);
        batch.Count("latestOnTime", completed && full <= batch.Promise);
        batch.Count("missingPromise", completed && (!batch.Promise.HasValue || !row.Log.Original.HasValue));
        if (completed && full is { } received && batch.Promise is { } promised && received > promised)
        {
            c["late"] = 1;
            c["delayDays"] = received.DayNumber - promised.DayNumber;
        }
        var firstOverdue = row.Pending && row.Promise < cutoff;
        var againOverdue = row.Returning && row.Rework!.Promise < cutoff;
        batch.Count("pending", actual && (row.Pending || row.Returning));
        batch.Count("urgentPending", row.Urgent && c.ContainsKey("pending"));
        batch.Count("overdue", actual && (firstOverdue || againOverdue));
        batch.Count("initialOverdue", actual && firstOverdue);
        batch.Count("reworkOverdue", actual && againOverdue);
        batch.Count("unconfirmed", actual && (row.Pending && row.Promise is null || row.Returning && row.Rework!.Promise is null));
        batch.Count("awaitingReceipt", actual && row.Active && (row.Delivered > row.Events.Where(e => e.Kind == "QualityReceived")
            .Sum(e => e.Quantity) || row.Rework?.ToReceive > 0));
        var issues = row.Log.OpenIssues();
        if (actual && issues.Length > 0) c["issues"] = issues.Length;
        var issue = issues.LastOrDefault() ?? entries.LastOrDefault(e => e.Kind == "Issue");
        batch.IssueType = issue?.IssueType ?? batch.IssueType;
        batch.Party = issue?.Party ?? batch.Party;
        foreach (var entry in entries.Where(e => Selected(SupplyRules.Day(e.At))))
        {
            if (entry.Kind is "Contact" or "ReworkContact") AddTo(c, "contacts", 1);
            if (entry.Kind is "Promise" or "ReworkPromise" && entry.Before.HasValue && entry.Before != entry.After)
                AddTo(c, "changes", 1);
        }
        AddEvents(batch);
        if (c.Count == 0 && batch.Quantities.Count == 0) return;
        batch.Count("unlinked", supplier is null);
        c["batches"] = 1;
        batches.Add(batch);
    }

    private void AddEvents(Batch batch)
    {
        var rounds = new Dictionary<Guid, int>();
        var counts = batch.Counts;
        foreach (var e in batch.Row.Events)
        {
            if (e.Kind == "Rework" && e.ReworkId is Guid cycle) rounds.TryAdd(cycle, rounds.Count + 1);
            if (!Selected(e.Date)) continue;
            var round = e.Reinspection && e.Kind == "Rework" ? e.PreviousReworkId : e.ReworkId;
            var keys = new List<string>();
            void Quantity(string metric)
            {
                AddTo(batch.Quantities, metric, e.Quantity);
                keys.Add(metric);
            }
            void Record(string metric)
            {
                AddTo(counts, metric, 1);
                keys.Add(metric);
            }
            string label;
            switch (e.Kind)
            {
                case "ExternalDelivered":
                    Quantity("delivered"); counts["deliveredBatches"] = 1; label = "首次交货"; break;
                case "QualityReceived":
                    Quantity("received"); counts["receivedBatches"] = 1; label = "首次收货"; break;
                case ExternalRework.Delivery:
                    Quantity("redelivered"); label = "重新交货"; break;
                case ExternalRework.Receipt:
                    Quantity("rereceived"); label = "重新收货"; break;
                default:
                    if (!ExternalRework.Inspection(e.Kind)) continue;
                    Record("judged");
                    var result = e.Disposition ?? e.Kind;
                    var (metric, text) = result switch
                    {
                        "Pass" => ("pass", "普通合格"),
                        ExternalInspectionDisposition.Concession => ("conceded", "让步接收"),
                        ExternalInspectionDisposition.Return => ("returned", "退货"),
                        "Rework" => ("rework", "返工"),
                        _ => ("scrap", "质检报废")
                    };
                    Quantity(metric);
                    if (metric != "pass") Record("problems");
                    if (e.SourceUnclear) Quantity("unclear");
                    else
                    {
                        Quantity(e.Reinspection ? "reinspected" : "inspected");
                        if (metric == "pass") Quantity(e.Reinspection ? "repass" : "firstPass");
                        if (metric == "rework") Quantity(e.Reinspection ? "rejectedAgain" : "firstRework");
                    }
                    if (metric == "rework") counts["reworkBatches"] = 1;
                    if (e.Kind == "Rework" && e.ReworkId.HasValue && e.Id == e.ReworkId) Record("rounds");
                    label = (e.SourceUnclear ? "来源待核" : e.Reinspection ? "复检" : "首检") + " · " + text;
                    break;
            }
            if (e.SourceUnclear || (e.Reinspection || e.Kind is ExternalRework.Delivery or ExternalRework.Receipt) && round is null)
                Record("unknownSource");
            if (query.Metric is not null && keys.Contains(query.Metric))
            {
                if (query.Metric == "rounds") round = e.ReworkId;
                batch.Hits.Add(new(new(e.Id, e.Date, label, e.Quantity, round,
                    round is Guid id && rounds.TryGetValue(id, out var number) ? number : null,
                    batch.CanTrace ? e.Reason : null), keys.ToArray()));
            }
        }
    }

    private static SupplyMonthGroup Group(string key, string label, IEnumerable<Batch> rows)
    {
        var counts = new Dictionary<string, decimal>();
        var units = new Dictionary<string, Dictionary<string, decimal>>();
        var distinct = new HashSet<(string Project, string Metric)>();
        foreach (var batch in rows)
        {
            foreach (var (metric, value) in batch.Counts)
            {
                if (metric is "projects" or "urgentProjects" or "normalProjects" && !distinct.Add((batch.Project, metric))) continue;
                AddTo(counts, metric, value);
                if (metric == "delayDays") counts["maxDelay"] = Math.Max(value, counts.GetValueOrDefault("maxDelay"));
            }
            if (batch.Quantities.Count == 0) continue;
            if (!units.TryGetValue(batch.Row.Unit, out var amounts)) units[batch.Row.Unit] = amounts = [];
            foreach (var (metric, value) in batch.Quantities) AddTo(amounts, metric, value);
        }
        return new(key, label, counts, units);
    }

    private SupplyMonthGroup SupplierGroup(IGrouping<string, Batch> rows)
    {
        var group = Group(rows.Key, suppliers[rows.Key], rows);
        var row = rows.First().Row;
        if (rows.Key == Unknown) return group;
        var supplier = directory[row.SupplierId!.Value];
        return group with
        {
            Owner = row.OwnerName,
            Collaborators = directoryVisible ? supplier.Collaborators.Select(p => p.DisplayName).ToArray() : [],
            Categories = directoryVisible ? supplier.CategoryIds.Where(categories.ContainsKey).Select(id => categories[id]).ToArray() : []
        };
    }

    public SupplyMonthReport Build(int pageSize)
    {
        if (query.Metric is { } metric) return new(month, cutoff, null, Details(metric, pageSize));
        static SupplyMonthOption[] Options(Dictionary<string, string> values) => values.OrderBy(p => p.Value)
            .Select(p => new SupplyMonthOption(p.Key, p.Value)).ToArray();
        var filters = new SupplyMonthFilters(Options(projects), Options(suppliers), owners.Values.OrderBy(o => o.DisplayName).ToArray(),
            labels.Order().ToArray(), directoryVisible);
        var delays = batches.Where(b => b.Matches("overdue")).GroupBy(b => (b.IssueType, b.Party))
            .Select(g => new SupplyMonthDelay(g.Key.IssueType, g.Key.Party, g.Count())).OrderByDescending(d => d.Batches).ToArray();
        return new(month, cutoff, new(filters, Group("", "全部", batches),
            batches.GroupBy(b => b.Project).Select(g => Group(g.Key, projects[g.Key], g)).OrderBy(g => g.Label).ToArray(),
            batches.GroupBy(b => b.Supplier).Select(SupplierGroup).OrderBy(g => g.Label).ToArray(),
            trend.Select(p => Group(p.Key.ToString("yyyy-MM"), p.Key.ToString("yyyy-MM"), p.Value)).ToArray(), delays), null);
    }

    private SupplyMonthPage Details(string metric, int pageSize)
    {
        var selected = batches.Where(b => (query.Unit is null || b.Row.Unit == query.Unit)
            && (query.IssueType is null || b.IssueType == query.IssueType) && (query.Party is null || b.Party == query.Party));
        if (metric == "maxDelay")
        {
            var max = selected.Select(b => b.Counts.GetValueOrDefault("delayDays")).DefaultIfEmpty().Max();
            selected = selected.Where(b => max > 0 && b.Counts.GetValueOrDefault("delayDays") == max);
        }
        else selected = selected.Where(b => b.Matches(metric));
        var hits = selected.SelectMany(b => b.Hits.Where(h => h.Metrics.Contains(metric)).Select(h => h.Event)
            .DefaultIfEmpty().Select(e => (Batch: b, Event: e)))
            .OrderByDescending(h => h.Event?.Date).ThenByDescending(h => h.Batch.Matches("overdue"))
            .ThenBy(h => h.Batch.Row.Project).ThenBy(h => h.Batch.Row.Package).ThenBy(h => h.Batch.Row.LotId).ToArray();
        var page = Math.Clamp(query.Page, 1, Math.Max(1, (hits.Length + pageSize - 1) / pageSize));
        var rows = hits.Skip((page - 1) * pageSize).Take(pageSize).Select(hit =>
        {
            var batch = hit.Batch;
            var row = batch.Row;
            var values = new Dictionary<string, decimal>(batch.Counts);
            foreach (var (name, qty) in batch.Quantities) values[name] = qty;
            return new SupplyMonthRow(row.ReleaseId, row.LotId, row.Project, row.Package, row.Drawing, row.Revision, row.Name,
                row.Supplier, row.Unit, row.Quantity, row.Log.Original, batch.Promise, batch.Receipt, row.Rework?.Promise,
                row.Stage, batch.Review, batch.CanTrace, values, hit.Event);
        }).ToArray();
        return new(page, pageSize, hits.Length, rows);
    }
}
