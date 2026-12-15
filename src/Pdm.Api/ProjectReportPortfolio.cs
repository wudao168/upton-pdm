using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api;

public static partial class ProjectReportBoards
{
    // 阶段列依次为设计、备料、装配、调试、验收、未识别。风险列按逾期、阻塞、其他排序。
    public sealed record ProjectSummary(bool HasPlans, bool HasDelivery, bool HasRisks,
        int[] Stages, int[] Warned, int[]? Late, int[]? Blocked, int[] Other, int[] Primary,
        int[]? Due, int[]? DueWarned, int[] RiskAge, int AgeUnknown,
        Sample?[] DeliveryTrend, Sample?[] DesignTrend, int?[] Opened, int?[] Closed);

    // 设计环节按 Gate 枚举顺序。并行数量分桶为 1、2、3、4 及以上。
    public sealed record DesignSummary(int[] Projects, int[] Tasks, int[] Late, int[] Today,
        int[] Overlap, int[] Parallel, int[] Staff, int[] Due, int Scheduled,
        int LateProjects, int DueProjects, int OverlapProjects,
        int[] Planned, int?[] Completed, int[][] Active);

    private static readonly int GateCount = Enum.GetValues<Gate>().Length;
    private const int StageCount = 6;
    private static int Bucket(int count) => Math.Min(count, 4) - 1;
    private static int StageIndex(Source root) => KnownStage(root.Plan?.CurrentStage) switch
    {
        Stage.Design => 0,
        Stage.MaterialPreparation => 1,
        Stage.Assembly => 2,
        Stage.Commissioning or Stage.ClientCommissioning => 3,
        Stage.AcceptanceProgress or Stage.FinalAcceptance => 4,
        _ => 5
    };

    // 周切换仅改变可从日期重建的趋势及计划。当前状态和未来 7 天均以本次读取的业务日为锚点。
    public static View Build(ProjectReportingView report, DateTimeOffset now, bool previous = false)
    {
        var today = BusinessDate(now);
        var monday = today.AddDays(-(((int)today.DayOfWeek + 6) % 7) - (previous ? 7 : 0));
        var project = new Projects(today, monday);
        var design = new Designs(today, monday);
        foreach (var family in Families(report, today))
        {
            project.Add(family);
            design.Add(family);
        }
        return new(report.GeneratedAt, report.SnapshotRefreshing, report.SnapshotRefreshFailed, report.CanViewCompany,
            previous ? "previous" : "current", monday, today, project.Result(), design.Result());
    }

    private static int?[] Events(DateOnly today, DateOnly monday) => Enumerable.Range(0, ScheduleDays)
        .Select(day => monday.AddDays(day) <= today ? (int?)0 : null).ToArray();

    private static void CountEvent(int?[] counts, DateOnly monday, DateOnly date)
    {
        int day = date.DayNumber - monday.DayNumber;
        if (day is >= 0 and < ScheduleDays) counts[day]++;
    }

    private static DateOnly? DueDate(ProjectPlanTask[] tasks) =>
        tasks.Length > 0 && tasks.All(task => task.PlannedFinish != default) ? tasks.Max(task => task.PlannedFinish) : null;

    // 每个点取截至当日的 30 个自然日。按主项目到期日入样，缺实际完成日期的已完成项目不猜测是否按时。
    private sealed class RateTrend(DateOnly today, DateOnly monday)
    {
        private readonly int[] totals = new int[ScheduleDays];
        private readonly int[] onTime = new int[ScheduleDays];

        public void Add(ProjectPlanTask[] tasks, DateOnly? date)
        {
            if (date is not { } due || tasks.Length == 0 || tasks.Any(t => Finished(t) && !t.ActualFinish.HasValue)) return;
            var offset = due.DayNumber - monday.DayNumber;
            var timely = tasks.All(task => task.ActualFinish <= due);
            for (int day = Math.Max(0, offset); day < ScheduleDays && day < offset + PeriodDays; day++)
            {
                totals[day]++;
                if (timely) onTime[day]++;
            }
        }

        public Sample?[] Result() => Enumerable.Range(0, ScheduleDays).Select(day =>
            monday.AddDays(day) <= today ? new Sample(onTime[day], totals[day]) : null).ToArray();
    }

    private sealed class Projects(DateOnly today, DateOnly monday)
    {
        private readonly int[] stages = new int[StageCount], warned = new int[StageCount], late = new int[StageCount],
            blocked = new int[StageCount], other = new int[StageCount], primary = new int[3], age = new int[4];
        private readonly int[] due = new int[ScheduleDays], dueWarned = new int[ScheduleDays];
        private readonly int?[] opened = Events(today, monday), closed = Events(today, monday);
        private readonly RateTrend delivery = new(today, monday), design = new(today, monday);
        private bool hasPlans, hasDelivery, hasRisks;
        private int unknown;

        public void Add(Family family)
        {
            var root = family.Root;
            var tasks = family.Work.Where(w => w.Delivery).Select(w => w.Task).ToArray();
            var agreed = HasAccess(root.Project, "project-plan", "project.plan.view") ? root.Project.DeliveryDate : null;
            var deadline = agreed ?? DueDate(tasks);
            delivery.Add(tasks, deadline);
            var designTasks = family.Work.Select(w => w.Task).Where(task => DesignGate(task).HasValue).ToArray();
            design.Add(designTasks, DueDate(designTasks));
            hasRisks = true; // 项目登记风险已按当前授权范围批量读取，统计不依赖 OPL。
            foreach (var risk in family.Risks)
            {
                CountEvent(opened, monday, BusinessDate(risk.CreatedAt));
                if (risk.Closed && risk.ClosedAt.HasValue) CountEvent(closed, monday, BusinessDate(risk.ClosedAt.Value));
            }
            if (!root.Active) return;
            var stage = StageIndex(root);
            stages[stage]++;
            hasPlans |= family.Work.Count > 0;
            hasDelivery |= deadline.HasValue;
            int? offset = tasks.Length > 0 && tasks.All(Finished) ? null : deadline?.DayNumber - today.DayNumber;
            var pending = family.Work.Where(w => w.Active && !Finished(w.Task)).ToArray();
            var blockedSince = pending.Where(w => w.Blocked).Min(w => (DateOnly?)w.Task.PlannedStart);
            var taskOverdue = pending.Where(w => w.Task.PlannedFinish != default && w.Task.PlannedFinish < today
                && (!w.Delivery || offset is not < 0)).Min(w => (DateOnly?)w.Task.PlannedFinish);
            var registered = family.Risks.Where(r => !r.Closed).Min(r => (DateOnly?)BusinessDate(r.CreatedAt));
            var issues = HasAccess(root.Project, "opl", "project.opl.view") && root.Item.OplOpenCount > 0;
            var hasOther = registered.HasValue || taskOverdue.HasValue || issues;
            var priority = offset < 0 ? 0 : blockedSince.HasValue ? 1 : hasOther ? 2 : -1;
            if (offset is >= 0 and < ScheduleDays)
            {
                due[offset.Value]++;
                if (priority >= 0) dueWarned[offset.Value]++;
            }
            if (priority < 0) return;
            warned[stage]++;
            primary[priority]++;
            if (offset < 0) late[stage]++;
            if (blockedSince.HasValue) blocked[stage]++;
            if (hasOther) other[stage]++;

            // 按首要风险计一次。只有 OPL 数量而无事件日期时，不用项目创建日期代替。
            int? days = priority switch
            {
                0 => -offset,
                1 => today.DayNumber - blockedSince?.DayNumber + 1,
                _ => Math.Max(today.DayNumber - (taskOverdue?.DayNumber ?? today.DayNumber),
                    today.DayNumber - (registered?.DayNumber ?? today.DayNumber + 1) + 1)
            };
            if (days is null or <= 0) unknown++;
            else age[days <= 3 ? 0 : days <= 7 ? 1 : days <= 14 ? 2 : 3]++;
        }

        public ProjectSummary Result() => new(hasPlans, hasDelivery, hasRisks, stages, warned,
            hasDelivery ? late : null, hasPlans ? blocked : null, other, primary,
            hasDelivery ? due : null, hasDelivery ? dueWarned : null, age, unknown, delivery.Result(), design.Result(),
            hasRisks ? opened : new int?[ScheduleDays], hasRisks ? closed : new int?[ScheduleDays]);
    }

    private sealed class Designs(DateOnly today, DateOnly monday)
    {
        private readonly int[] projects = new int[GateCount], tasks = new int[GateCount], late = new int[GateCount],
            todayDue = new int[GateCount], parallel = new int[4], due = new int[ScheduleDays], planned = new int[ScheduleDays];
        private readonly int?[] completed = Events(today, monday);
        private readonly int[][] active = Enumerable.Range(0, GateCount).Select(_ => new int[ScheduleDays]).ToArray();
        private readonly List<(Guid Root, int Gate)> assigned = [];
        private readonly Dictionary<string, HashSet<Guid>?[]> people = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<(int Index, HashSet<Guid> Projects)> slots = [];
        private int lateProjects, dueProjects;
        private bool hasDesign;

        public void Add(Family family)
        {
            var open = new HashSet<int>();
            var inPlan = new HashSet<(int Gate, int Day)>();
            bool overdue = false, soon = false;
            foreach (var work in family.Work)
            {
                var task = work.Task;
                if (DesignGate(task) is not { } category) continue;
                hasDesign = true;
                int gate = (int)category;
                var day = task.PlannedFinish.DayNumber - monday.DayNumber;
                if (day is >= 0 and < ScheduleDays) planned[day]++;
                if (task.ActualFinish.HasValue) CountEvent(completed, monday, task.ActualFinish.Value);
                if (task.PlannedStart != default)
                {
                    var from = Math.Max(0, task.PlannedStart.DayNumber - monday.DayNumber);
                    for (int i = from; i < ScheduleDays && i <= day; i++)
                        if (inPlan.Add((gate, i))) active[gate][i]++;
                }
                if (!family.Root.Active || !work.Active || Finished(task)) continue;
                if (open.Add(gate)) projects[gate]++;
                tasks[gate]++;
                var delta = task.PlannedFinish.DayNumber - today.DayNumber;
                if (task.PlannedFinish != default && delta < 0)
                {
                    late[gate]++;
                    overdue = true;
                }
                if (delta is >= 0 and < ScheduleDays)
                {
                    due[delta]++;
                    if (delta == 0) todayDue[gate]++;
                    soon = true;
                }
                Assign(family.Root.Project.Id, gate, task);
            }
            if (open.Count > 0) parallel[Bucket(open.Count)]++;
            if (overdue) lateProjects++;
            if (soon) dueProjects++;
        }

        // 按人、自然日索引，每项任务无论多少人、多少个重叠日都只计一次。
        private void Assign(Guid root, int gate, ProjectPlanTask task)
        {
            if (task.PlannedStart == default || task.PlannedFinish < task.PlannedStart) return;
            var first = Math.Max(0, task.PlannedStart.DayNumber - today.DayNumber);
            var last = Math.Min(ScheduleDays - 1, task.PlannedFinish.DayNumber - today.DayNumber);
            if (first > last) return;
            var assignees = (task.Assignee ?? "").Split(['、', ',', '，', ';', '；'],
                StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (assignees.Length == 0) return;
            var index = assigned.Count;
            assigned.Add((root, gate));
            foreach (var person in assignees)
            {
                if (!people.TryGetValue(person, out var calendar)) people[person] = calendar = new HashSet<Guid>?[ScheduleDays];
                for (int day = first; day <= last; day++)
                {
                    var roots = calendar[day] ??= [];
                    roots.Add(root);
                    slots.Add((index, roots));
                }
            }
        }

        public DesignSummary? Result()
        {
            if (!hasDesign) return null;
            var overlap = new int[GateCount];
            var affected = new HashSet<Guid>();
            foreach (var index in slots.Where(slot => slot.Projects.Count > 1).Select(slot => slot.Index).Distinct())
            {
                overlap[assigned[index].Gate]++;
                affected.Add(assigned[index].Root);
            }
            var staff = new int[4];
            foreach (var calendar in people.Values)
                staff[Bucket(calendar.Max(roots => roots?.Count ?? 0))]++;
            return new(projects, tasks, late, todayDue, overlap, parallel, staff, due, assigned.Count,
                lateProjects, dueProjects, affected.Count, planned, completed, active);
        }
    }
}
