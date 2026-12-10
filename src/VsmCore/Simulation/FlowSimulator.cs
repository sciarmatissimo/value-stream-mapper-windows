// Discrete-event simulation of a value-stream map. Time advances from
// event to event (a unit finishing, a shift opening or closing), so the
// result at any simulated time is identical whatever the playback speed
// or frame rate. Models work centers in parallel, per-process shift
// calendars, maximum stock with upstream blocking, and percentage
// splits between outgoing material flows.

namespace VsmCore.Simulation;

/// <summary>Simple shift calendar: the first HoursPerDay hours of the first DaysPerWeek days of each week.</summary>
public readonly record struct WorkCalendar(double HoursPerDay, int DaysPerWeek)
{
    public const double Day = 86_400;

    public bool NeverOpen => HoursPerDay <= 0 || DaysPerWeek <= 0;

    public bool IsOpen(double t)
    {
        if (NeverOpen) return false;
        var d = Math.Floor(t / Day);
        return (int)d % 7 < DaysPerWeek && t - d * Day < HoursPerDay * 3600;
    }

    /// <summary>First instant ≥ t at which the calendar is open.</summary>
    public double NextOpen(double t)
    {
        if (NeverOpen) return double.PositiveInfinity;
        if (IsOpen(t)) return t;
        var d = (int)Math.Floor(t / Day) + 1;
        while (d % 7 >= DaysPerWeek) d++;
        return d * Day;
    }

    /// <summary>End of the open window containing t (t must be open).</summary>
    public double NextClose(double t) => Math.Floor(t / Day) * Day + Math.Min(HoursPerDay, 24) * 3600;

    /// <summary>Wall-clock time at which `work` seconds of open time, started at `start`, are completed.</summary>
    public double Finish(double start, double work)
    {
        if (NeverOpen) return double.PositiveInfinity;
        var t = NextOpen(start);
        var remaining = work;
        while (true)
        {
            var close = NextClose(t);
            if (t + remaining <= close) return t + remaining;
            remaining -= close - t;
            t = NextOpen(close);
        }
    }
}

public enum SimulationHorizon { Day, Week }

public static class SimulationHorizonInfo
{
    public static double Seconds(this SimulationHorizon h) => h == SimulationHorizon.Day ? 86_400 : 604_800;
    public static string Label(this SimulationHorizon h) => h == SimulationHorizon.Day ? "1 day" : "1 week";
}

public sealed class FlowSimulator
{
    public enum Role { Source, Sink, Process, Relay, Buffer }

    public sealed class Node
    {
        public VsmElement Element { get; }
        public Role Role { get; }
        public int Servers { get; }
        public double Interval { get; }
        public WorkCalendar Calendar { get; }
        public double? Capacity { get; }
        public bool StopUpstreamWhenFull { get; }
        public double Queue { get; set; }
        public double InitialQueue { get; }
        public double PeakQueue { get; set; }
        public List<double> Busy { get; } = new();
        public List<Node> Blocked { get; } = new();
        public bool OverCapacity { get; set; }
        public double OpenTime { get; set; }
        public double BusyTime { get; set; }
        public double BlockedTime { get; set; }
        public double Completed { get; set; }
        public List<Node> Preds { get; } = new();
        public List<Node> Succs { get; } = new();
        public List<double> Weights { get; set; } = new();
        public List<double> Credits { get; set; } = new();
        public double FlowFraction { get; set; } = 1;
        public double Load { get; set; }

        public Node(VsmElement element, Role role, int servers, double interval, WorkCalendar calendar,
            double queue, double? capacity, bool stopUpstreamWhenFull)
        {
            Element = element; Role = role; Servers = Math.Max(servers, 1); Interval = interval; Calendar = calendar;
            Queue = queue; InitialQueue = queue; PeakQueue = queue; Capacity = capacity; StopUpstreamWhenFull = stopUpstreamWhenFull;
        }

        public bool IsActive => Role != Role.Buffer;
        public double QueueDelta => Queue - InitialQueue;
        public bool IsFull => Capacity is double c && Queue >= c;
        public double Utilization => OpenTime > 0 ? BusyTime / OpenTime : 0;
        public double BlockedFraction => OpenTime > 0 ? BlockedTime / OpenTime : 0;
        public double WaitingFraction => Math.Max(0, 1 - Utilization - BlockedFraction);

        /// <summary>Smooth weighted round-robin: deterministic split by share.</summary>
        public Node? ChooseSuccessor()
        {
            if (Succs.Count == 0) return null;
            int best = 0;
            for (int i = 0; i < Succs.Count; i++)
            {
                Credits[i] += Weights[i];
                if (Credits[i] > Credits[best]) best = i;
            }
            Credits[best] -= Weights.Sum();
            return Succs[best];
        }
    }

    public readonly record struct Token(double FromX, double FromY, double ToX, double ToY, double Depart, double Arrive, bool IsInfo);

    private readonly record struct InfoEdge(double StartX, double StartY, double EndX, double EndY, double Phase);

    public ValueStreamMap Map { get; }
    public SimulationHorizon Horizon { get; }
    public double Takt { get; }
    public bool TaktIsEstimated { get; }
    public WorkCalendar DefaultCalendar { get; }
    /// <summary>Simulated seconds per real second at 1× (one working day in about 3 minutes).</summary>
    public double SimPerReal { get; }
    /// <summary>Total time within the horizon during which at least one calendar is open.</summary>
    public double ActiveLength { get; }

    public List<Node> Nodes { get; } = new();
    private readonly Dictionary<Guid, Node> nodeById = new();
    public List<Node> ActiveDownstreamFirst { get; private set; } = new();
    public Node? Constraint { get; private set; }
    private readonly List<InfoEdge> infoEdges = new();
    private double lastInfoPulse = double.NegativeInfinity;
    private readonly Dictionary<(Guid, Guid), double> lastTokenOnEdge = new();

    public double Now { get; private set; }
    public double ActiveElapsed { get; private set; }
    public double Shipped { get; private set; }
    public List<Token> Tokens { get; } = new();

    public double SimTime => Now;
    public bool IsFinished => Now >= Horizon.Seconds();
    public double Progress => ActiveLength > 0 ? Math.Min(ActiveElapsed / ActiveLength, 1) : 1;
    public double TokenTravel => 0.45 * SimPerReal;

    public FlowSimulator(ValueStreamMap map, SimulationHorizon horizon = SimulationHorizon.Day)
    {
        Map = map;
        Horizon = horizon;
        if (map.TaktTime is double t) { Takt = Math.Max(t, 0.5); TaktIsEstimated = false; }
        else
        {
            var cts = map.Elements.Where(e => e.Metrics.LineCycleTime != null).Select(e => e.Metrics.LineCycleTime!.Value).ToList();
            Takt = Math.Max(cts.Count > 0 ? cts.Max() : 60, 1);
            TaktIsEstimated = true;
        }
        var hours = map.AvailableTimePerDay > 0 ? Math.Min(map.AvailableTimePerDay / 3600, 24) : 8;
        DefaultCalendar = new WorkCalendar(hours, Math.Clamp(map.WorkingDaysPerWeek ?? 5, 1, 7));
        SimPerReal = hours * 3600 / 180;

        var calendars = new HashSet<WorkCalendar> { DefaultCalendar };
        BuildGraph(calendars);
        ActiveLength = UnionOpenTime(calendars, horizon.Seconds());
        ComputeLoads();
    }

    // MARK: Graph construction

    private void BuildGraph(HashSet<WorkCalendar> calendars)
    {
        var materialKinds = new HashSet<ConnectionKind> { ConnectionKind.Push, ConnectionKind.MaterialFlow, ConnectionKind.Withdrawal };
        var material = Map.Connections.Where(c => materialKinds.Contains(c.Kind)).ToList();
        var inPath = new HashSet<Guid>();
        foreach (var c in material) { inPath.Add(c.FromId); inPath.Add(c.ToId); }

        foreach (var e in Map.Elements.Where(e => inPath.Contains(e.Id)))
        {
            var node = MakeNode(e);
            Nodes.Add(node);
            nodeById[e.Id] = node;
            if (node.IsActive) calendars.Add(node.Calendar);
        }

        var shares = new Dictionary<(Guid, Guid), double?>();
        foreach (var c in material)
        {
            if (!nodeById.TryGetValue(c.FromId, out var u) || !nodeById.TryGetValue(c.ToId, out var v) || u == v) continue;
            if (!u.Succs.Contains(v)) { u.Succs.Add(v); shares[(c.FromId, c.ToId)] = c.SharePercent; }
            if (!v.Preds.Contains(u)) v.Preds.Add(u);
        }
        foreach (var u in Nodes)
        {
            var given = u.Succs.Select(s => shares.TryGetValue((u.Element.Id, s.Element.Id), out var sh) ? sh : null).ToList();
            var specified = given.Where(g => g != null).Sum(g => Math.Max(g!.Value, 0));
            var unspecified = given.Count(g => g == null);
            var rest = unspecified > 0 ? Math.Max(100 - specified, 0) / unspecified : 0;
            var w = given.Select(g => g is double d ? Math.Max(d, 0) : rest).ToList();
            if (w.Sum() <= 0) w = w.Select(_ => 1.0).ToList();
            u.Weights = w;
            u.Credits = w.Select(_ => 0.0).ToList();
        }

        // Settle right-to-left so freed room propagates upstream in one pass.
        ActiveDownstreamFirst = Nodes.Where(n => n.IsActive).OrderByDescending(n => n.Element.X).ToList();

        int index = 0;
        foreach (var c in Map.Connections.Where(c => c.Kind.IsInformation()))
        {
            var from = Map.Element(c.FromId); var to = Map.Element(c.ToId);
            if (from != null && to != null)
            {
                var g = ConnectionGeometry.Between(from, to);
                infoEdges.Add(new InfoEdge(g.StartX, g.StartY, g.EndX, g.EndY, index * 0.9));
            }
            index++;
        }
    }

    private Node MakeNode(VsmElement e)
    {
        var m = e.Metrics;
        var uptime = Math.Max((m.UptimePercent ?? 100) / 100, 0.05);
        var own = new WorkCalendar(Math.Min(m.HoursPerDay ?? DefaultCalendar.HoursPerDay, 24),
            Math.Clamp(m.DaysPerWeek ?? DefaultCalendar.DaysPerWeek, 0, 7));
        var stop = m.StopUpstreamWhenFull ?? true;
        if (e.Kind == ElementKind.Customer) return new Node(e, Role.Sink, 1, Takt, DefaultCalendar, 0, null, stop);
        if (e.Kind == ElementKind.Supplier) return new Node(e, Role.Source, 1, Takt, DefaultCalendar, 0, null, stop);
        if (e.Kind.SupportsProcessMetrics())
        {
            var ct = m.EffectiveCycleTime is double c ? Math.Max(c / uptime, 0.1) : Takt;
            return new Node(e, Role.Process, m.WorkCenters ?? 1, ct, own, m.InventoryQty ?? 0, null, stop);
        }
        if (e.Kind.HoldsInventory())
            return new Node(e, Role.Buffer, 1, 0, DefaultCalendar, m.InventoryQty ?? 0, m.MaxQuantity is double mq && mq > 0 ? mq : null, stop);
        return new Node(e, Role.Relay, 1, Math.Max(Takt / 6, 0.5), DefaultCalendar, 0, null, stop);
    }

    private static double UnionOpenTime(HashSet<WorkCalendar> calendars, double limit)
    {
        double total = 0;
        for (int d = 0; d * WorkCalendar.Day < limit; d++)
        {
            var open = calendars.Where(c => d % 7 < c.DaysPerWeek).Select(c => Math.Min(c.HoursPerDay, 24)).ToList();
            var longest = open.Count > 0 ? open.Max() : 0;
            total += Math.Min(longest * 3600, limit - d * WorkCalendar.Day);
        }
        return total;
    }

    /// <summary>Share of the total flow through each node and the load it puts on the node's capacity (1.0 = exactly meets takt).</summary>
    private void ComputeLoads()
    {
        var roots = Nodes.Where(n => n.Preds.Count == 0).ToList();
        for (int pass = 0; pass < 60; pass++)
        {
            foreach (var n in Nodes.Where(n => n.Preds.Count > 0))
            {
                double f = 0;
                foreach (var p in n.Preds)
                {
                    var i = p.Succs.IndexOf(n);
                    if (i < 0) continue;
                    var total = p.Weights.Sum();
                    f += p.FlowFraction * (total > 0 ? p.Weights[i] / total : 0);
                }
                n.FlowFraction = Math.Min(f, 3);
            }
            foreach (var r in roots) r.FlowFraction = 1;
        }
        static double WeekOpen(WorkCalendar c) => c.HoursPerDay * c.DaysPerWeek;
        foreach (var n in Nodes.Where(n => n.Role == Role.Process))
        {
            var availability = WeekOpen(n.Calendar) > 0 ? WeekOpen(DefaultCalendar) / WeekOpen(n.Calendar) : double.PositiveInfinity;
            n.Load = n.FlowFraction * (n.Interval / n.Servers) / Takt * availability;
        }
        Node? best = null;
        foreach (var n in Nodes.Where(n => n.Role == Role.Process))
            if (best == null || n.Load > best.Load) best = n;   // ties: first listed, as in the Apple app
        Constraint = best;
    }

    // MARK: Stepping

    /// <summary>Playback entry point: advances by realSeconds of wall time at the given speed.</summary>
    public void Advance(double realSeconds, double speed) =>
        AdvanceBy(Math.Min(Math.Max(realSeconds, 0), 0.25) * SimPerReal * speed);

    public void RunToEnd() => AdvanceBy(double.PositiveInfinity);

    /// <summary>Advances by dt seconds of active time. Periods in which every calendar is closed are skipped without consuming dt.</summary>
    public void AdvanceBy(double dt)
    {
        if (dt <= 0 || IsFinished) return;
        var budget = dt;
        var end = Horizon.Seconds();
        int guardCount = 0;
        while (budget > 0 && Now < end && guardCount < 5_000_000)
        {
            guardCount++;
            Settle();
            var next = Math.Min(NextEventTime(), end);
            var anyOpen = ActiveDownstreamFirst.Any(n => n.Calendar.IsOpen(Now));
            if (!anyOpen) Now = next;
            else
            {
                var step = Math.Min(next - Now, budget);
                Accumulate(step);
                Now += step;
                budget -= step;
                ActiveElapsed += step;
            }
            CompleteFinished();
        }
        Settle();
        SpawnInfoPulses();
        Tokens.RemoveAll(t => t.Arrive < Now);
    }

    private double NextEventTime()
    {
        var t = double.PositiveInfinity;
        foreach (var n in ActiveDownstreamFirst)
        {
            if (n.Busy.Count > 0) t = Math.Min(t, n.Busy.Min());
            t = Math.Min(t, n.Calendar.IsOpen(Now) ? n.Calendar.NextClose(Now) : n.Calendar.NextOpen(Now));
        }
        return t > Now ? t : Now;
    }

    private void Accumulate(double dt)
    {
        if (dt <= 0) return;
        foreach (var n in ActiveDownstreamFirst)
        {
            if (!n.Calendar.IsOpen(Now)) continue;
            n.OpenTime += dt;
            n.BusyTime += dt * n.Busy.Count / n.Servers;
            n.BlockedTime += dt * n.Blocked.Count / n.Servers;
        }
    }

    private void CompleteFinished()
    {
        foreach (var n in ActiveDownstreamFirst)
        {
            var done = n.Busy.RemoveAll(f => f <= Now + 1e-9);
            for (int i = 0; i < done; i++)
            {
                n.Completed += 1;
                if (n.Role == Role.Sink) { Shipped += 1; continue; }
                var target = n.ChooseSuccessor();
                if (target == null) { if (n.Role != Role.Source) Shipped += 1; continue; }
                if (target.IsFull && target.StopUpstreamWhenFull) n.Blocked.Add(target);
                else Deliver(n, target);
            }
        }
    }

    private void Deliver(Node from, Node to)
    {
        to.Queue += 1;
        to.PeakQueue = Math.Max(to.PeakQueue, to.Queue);
        if (to.Capacity is double cap && to.Queue > cap) to.OverCapacity = true;
        SpawnToken(from, to);
    }

    /// <summary>Start every unit that can start now and release blocked units for which room has appeared; repeat until stable.</summary>
    private void Settle()
    {
        bool changed = true;
        int passes = 0;
        while (changed && passes < 1000)
        {
            changed = false;
            passes++;
            foreach (var n in ActiveDownstreamFirst)
            {
                if (n.Blocked.Count > 0)
                {
                    var still = new List<Node>();
                    foreach (var target in n.Blocked)
                    {
                        if (target.IsFull) still.Add(target);
                        else { Deliver(n, target); changed = true; }
                    }
                    n.Blocked.Clear();
                    n.Blocked.AddRange(still);
                }
                if (!n.Calendar.IsOpen(Now)) continue;
                while (n.Busy.Count + n.Blocked.Count < n.Servers)
                {
                    if (n.Role == Role.Relay && n.Succs.Count > 0 && !n.Succs.Any(s => s.Queue < 3)) break;
                    if (n.Role != Role.Source && !Pull(n)) break;
                    n.Busy.Add(n.Calendar.Finish(Now, n.Interval));
                    changed = true;
                }
            }
        }
    }

    /// <summary>Take one unit from this node's own queue or the fullest upstream stock.</summary>
    private bool Pull(Node node)
    {
        if (node.Queue >= 1) { node.Queue -= 1; return true; }
        Node? upstream = null;
        foreach (var p in node.Preds)
            if (!p.IsActive && p.Queue >= 1 && (upstream == null || p.Queue > upstream.Queue)) upstream = p;
        if (upstream == null) return false;
        upstream.Queue -= 1;
        SpawnToken(upstream, node);
        return true;
    }

    private void SpawnToken(Node from, Node to)
    {
        var key = (from.Element.Id, to.Element.Id);
        // One dot may stand for several units when flow is faster than the eye.
        if (lastTokenOnEdge.TryGetValue(key, out var last) && Now - last < TokenTravel / 8) return;
        if (Tokens.Count >= 300) return;
        lastTokenOnEdge[key] = Now;
        var g = ConnectionGeometry.Between(from.Element, to.Element);
        Tokens.Add(new Token(g.StartX, g.StartY, g.EndX, g.EndY, Now, Now + TokenTravel, false));
    }

    private void SpawnInfoPulses()
    {
        var interval = Math.Max(Takt * 6, DefaultCalendar.HoursPerDay * 3600 / 40);
        if (Now - lastInfoPulse < interval || IsFinished) return;
        lastInfoPulse = Now;
        foreach (var edge in infoEdges)
        {
            if (Tokens.Count >= 300) break;
            var delay = edge.Phase * 0.12 * SimPerReal;
            Tokens.Add(new Token(edge.StartX, edge.StartY, edge.EndX, edge.EndY, Now + delay, Now + delay + TokenTravel * 2, true));
        }
    }

    // MARK: Diagnostics

    private bool IsWarm(Node n) => n.OpenTime > Takt * 5;

    /// <summary>Units gained since the start in the stocks feeding a process.</summary>
    public double UpstreamGrowth(Node node) =>
        node.Preds.Where(p => !p.IsActive).Sum(p => p.QueueDelta) + Math.Max(node.QueueDelta, 0);

    private bool GrowthIsSignificant(Node n) => UpstreamGrowth(n) >= Math.Max(10, 0.05 * n.Completed);

    /// <summary>0 = fine, 1 = work-in-process growing in front of it, 2 = the bottleneck: the single process with the least capacity relative to the flow it must carry.</summary>
    public int BottleneckLevel(Node node)
    {
        if (node.Role != Role.Process || !IsWarm(node)) return 0;
        if (node == Constraint && (node.Load > 1.0 || (node.Utilization > 0.9 && GrowthIsSignificant(node)))) return 2;
        return GrowthIsSignificant(node) ? 1 : 0;
    }

    public bool IsBlocked(Node node) => node.Role == Role.Process && node.Blocked.Count > 0;

    public bool IsStarving(Node node) =>
        (node.Role == Role.Process || node.Role == Role.Sink) && IsWarm(node) && node.WaitingFraction > 0.25
        && node.Busy.Count == 0 && node.Blocked.Count == 0 && node.Calendar.IsOpen(Now);

    // MARK: Summary

    public sealed record Accumulation(VsmElement Element, double Delta, double Final, double Peak);
    public sealed record ConstraintInfo(VsmElement Element, double Interval, double Utilization, double UpstreamGrowth, double Load);
    public sealed record Starved(VsmElement Element, double Fraction);
    public sealed record UtilizationInfo(VsmElement Element, int WorkCenters, double LineCycle, double Utilization, double Waiting, double Blocked, double Produced);
    public sealed record StockLimit(VsmElement Element, double Capacity, double Peak, bool Exceeded);

    public sealed record Summary(string Horizon, double Shipped, double Demand, double SimTime, double Takt,
        List<Accumulation> Accumulations, List<ConstraintInfo> Constraints, List<Starved> StarvedSteps,
        List<UtilizationInfo> Utilization, List<StockLimit> StockLimits);

    public Summary GetSummary()
    {
        var accumulations = Nodes
            .Where(n => (!n.IsActive || n.Role == Role.Process) && n.QueueDelta > 0.5)
            .OrderByDescending(n => n.QueueDelta).Take(5)
            .Select(n => new Accumulation(n.Element, n.QueueDelta, n.Queue, n.PeakQueue)).ToList();
        var constraints = Nodes.Where(n => BottleneckLevel(n) == 2)
            .Select(n => new ConstraintInfo(n.Element, n.Interval / n.Servers, n.Utilization, UpstreamGrowth(n), n.Load)).ToList();
        var starved = Nodes
            .Where(n => (n.Role == Role.Process || n.Role == Role.Sink) && IsWarm(n) && n.WaitingFraction > 0.25)
            .OrderByDescending(n => n.WaitingFraction).Take(3)
            .Select(n => new Starved(n.Element, n.WaitingFraction)).ToList();
        var utilization = Nodes.Where(n => n.Role == Role.Process).OrderBy(n => n.Element.X)
            .Select(n => new UtilizationInfo(n.Element, n.Servers, n.Interval / n.Servers, n.Utilization, n.WaitingFraction, n.BlockedFraction, n.Completed)).ToList();
        var limits = Nodes.Where(n => n.Capacity != null)
            .Select(n => new StockLimit(n.Element, n.Capacity!.Value, n.PeakQueue, n.OverCapacity)).ToList();
        var sink = Nodes.FirstOrDefault(n => n.Role == Role.Sink);
        var sinkOpen = sink?.OpenTime ?? ActiveElapsed;
        return new Summary(Horizon.Label(), Shipped, Math.Floor(sinkOpen / Takt), Now, Takt, accumulations, constraints, starved, utilization, limits);
    }
}

/// <summary>Anchor points on the edges of two element frames.</summary>
public readonly record struct ConnectionGeometry(double StartX, double StartY, double EndX, double EndY)
{
    public double MidX => (StartX + EndX) / 2;
    public double MidY => (StartY + EndY) / 2;
    public double Angle => Math.Atan2(EndY - StartY, EndX - StartX);
    public double Length => Math.Sqrt((EndX - StartX) * (EndX - StartX) + (EndY - StartY) * (EndY - StartY));

    public static ConnectionGeometry Between(VsmElement from, VsmElement to)
    {
        var (sx, sy) = EdgePoint(from, to.X, to.Y);
        var (ex, ey) = EdgePoint(to, from.X, from.Y);
        return new ConnectionGeometry(sx, sy, ex, ey);
    }

    /// <summary>Intersection of the centre→target segment with the element's frame.</summary>
    public static (double X, double Y) EdgePoint(VsmElement e, double targetX, double targetY)
    {
        var (w, h) = e.Size;
        var dx = targetX - e.X; var dy = targetY - e.Y;
        if (dx == 0 && dy == 0) return (e.X, e.Y);
        var sx = dx != 0 ? (w / 2) / Math.Abs(dx) : double.MaxValue;
        var sy = dy != 0 ? (h / 2) / Math.Abs(dy) : double.MaxValue;
        var t = Math.Min(sx, sy);
        return (e.X + dx * t, e.Y + dy * t);
    }

    public static double DistanceToSegment(double px, double py, double ax, double ay, double bx, double by)
    {
        var abx = bx - ax; var aby = by - ay;
        var len = abx * abx + aby * aby;
        if (len <= 0) return Math.Sqrt((px - ax) * (px - ax) + (py - ay) * (py - ay));
        var t = Math.Clamp(((px - ax) * abx + (py - ay) * aby) / len, 0, 1);
        var cx = ax + abx * t; var cy = ay + aby * t;
        return Math.Sqrt((px - cx) * (px - cx) + (py - cy) * (py - cy));
    }
}
