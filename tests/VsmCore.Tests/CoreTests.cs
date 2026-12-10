using VsmCore;
using VsmCore.Import;
using VsmCore.Simulation;
using Xunit;

namespace VsmCore.Tests;

public class ModelAndJsonTests
{
    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    [Fact]
    public void TaktTimeMatchesWorkedExample()
    {
        var map = new ValueStreamMap("t") { CustomerDemandPerDay = 240, AvailableTimePerDay = 480 * 60 };
        Assert.Equal(120, map.TaktTime);
        Assert.Null(new ValueStreamMap("x").TaktTime);
    }

    [Fact]
    public void EffectiveMachineCycleTimeMatchesWorkedExample()
    {
        var m = new ElementMetrics { CycleTime = 50, ChangeoverTime = 30, BatchSize = 30 };
        Assert.Equal(51, m.EffectiveCycleTime);
    }

    [Fact]
    public void OpensVsmapWrittenByTheAppleApp()
    {
        var map = MapJson.Deserialize(File.ReadAllBytes(Fixture("sample.vsmap")));
        Assert.Equal("Stamping Value Stream (Example)", map.Title);
        Assert.Equal(MapState.Current, map.State);
        Assert.Equal(13, map.Elements.Count);
        Assert.Equal(15, map.Connections.Count);
        Assert.Equal(60, map.TaktTime);
        var stamping = map.Elements.Single(e => e.Name == "Stamping");
        Assert.Equal(ElementKind.Process, stamping.Kind);
        Assert.Equal(1, stamping.Metrics.CycleTime);
        Assert.Equal(3600, stamping.Metrics.ChangeoverTime);
        Assert.Equal("2 weeks", stamping.Metrics.Epex);
        Assert.Contains(map.Elements, e => e.Kind == ElementKind.TruckShipment);
        var orders = map.Connections.Single(c => c.Label == "Orders");
        Assert.Equal(ConnectionKind.ElectronicInfo, orders.Kind);
        Assert.Equal(map.Elements.Single(e => e.Kind == ElementKind.Customer).Id, orders.FromId);
    }

    [Fact]
    public void JsonRoundTripKeepsAppleFormat()
    {
        var original = File.ReadAllText(Fixture("sample.vsmap"));
        var map = MapJson.Deserialize(original);
        var json = MapJson.Serialize(map);
        Assert.Contains("\"kind\": \"truckShipment\"", json);
        Assert.Contains("\"state\": \"Current State\"", json);
        Assert.Contains("\"fromID\":", json);
        Assert.Contains("\"usesITSystem\":", json);
        Assert.Matches("\"createdAt\": \"\\d{4}-\\d{2}-\\d{2}T\\d{2}:\\d{2}:\\d{2}Z\"", json);
        Assert.Matches("\"id\": \"[0-9A-F-]{36}\"", json); // uppercase UUIDs like Swift
        Assert.DoesNotContain("\"cycleTime\": null", json);  // nil keys omitted like Swift
        var again = MapJson.Deserialize(json);
        Assert.Equal(map.Elements.Count, again.Elements.Count);
        Assert.Equal(map.Connections[0].FromId, again.Connections[0].FromId);
        Assert.Equal(map.Elements.Single(e => e.Name == "Coils").Metrics.InventoryQty, again.Elements.Single(e => e.Name == "Coils").Metrics.InventoryQty);
    }

    [Fact]
    public void SampleMapAnalysisMatchesAppleApp()
    {
        var store = new MapStore(Path.Combine(Path.GetTempPath(), "vsm-tests-" + Guid.NewGuid()));
        var map = store.CreateSampleMap();
        Assert.Equal(60, map.TaktTime);
        Assert.Equal(new[] { "Coils", "Stamping", "Stamped", "Production Control", "Welding", "Welded", "Assembly", "Finished" }, map.TimelineElements.Select(e => e.Name));
        Assert.Equal(5, map.InventoryDays(map.Elements.Single(e => e.Name == "Coils")));
        Assert.Equal(86, map.TotalProcessingTime);
        Assert.Equal(76, map.TotalValueCreatingTime);
        Assert.InRange(map.ProductionLeadTimeDays, 16.7, 16.8);
        Assert.NotNull(map.ProcessCycleEfficiency);
    }

    [Fact]
    public void StorePersistsAndReloads()
    {
        var dir = Path.Combine(Path.GetTempPath(), "vsm-tests-" + Guid.NewGuid());
        var store = new MapStore(dir);
        var map = store.CreateMap("Persist me");
        map.CustomerDemandPerDay = 100;
        store.Update(map);
        var reloaded = new MapStore(dir);
        Assert.Single(reloaded.Maps);
        Assert.Equal("Persist me", reloaded.Maps[0].Title);
        Assert.Equal(100, reloaded.Maps[0].CustomerDemandPerDay);
        reloaded.Delete(reloaded.Maps[0]);
        Assert.Empty(new MapStore(dir).Maps);
    }

    [Fact]
    public void DeriveFutureStateDuplicatesWithNewIdentity()
    {
        var store = new MapStore(Path.Combine(Path.GetTempPath(), "vsm-tests-" + Guid.NewGuid()));
        var current = store.CreateSampleMap();
        var future = store.Duplicate(current, MapState.Future);
        Assert.NotEqual(current.Id, future.Id);
        Assert.Equal(MapState.Future, future.State);
        Assert.EndsWith("Future State", future.Title);
        Assert.Equal(current.Elements.Count, future.Elements.Count);
    }
}

public class ImportTests
{
    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);
    private static ValueStreamMap Import(string csv, string name = "x.csv") =>
        MapImportService.ImportMap(System.Text.Encoding.UTF8.GetBytes(csv), name);

    [Fact]
    public void CsvParserHandlesQuotesSemicolonsAndCrlf()
    {
        var rows = CsvTable.Parse("﻿Name;Type;Note\r\n\"Steel; Co.\";Supplier;\"She said \"\"hi\"\"\"\r\nCoils;Inventory;\"multi\nline\"\r\n");
        Assert.Equal(3, rows.Count);
        Assert.Equal(new[] { "Name", "Type", "Note" }, rows[0]);
        Assert.Equal(new[] { "Steel; Co.", "Supplier", "She said \"hi\"" }, rows[1]);
        Assert.Equal(new[] { "Coils", "Inventory", "multi\nline" }, rows[2]);
    }

    [Fact]
    public void NumbersAcceptBothDecimalStyles()
    {
        Assert.Equal(460, MapImportService.ParseNumber("460"));
        Assert.Equal(12.5, MapImportService.ParseNumber("12,5"));
        Assert.Equal(2300, MapImportService.ParseNumber("2 300"));
        Assert.Null(MapImportService.ParseNumber("n/a"));
    }

    [Fact]
    public void BundledTemplateImportsCompletely()
    {
        var map = Import(MapImportService.TemplateCsv, MapImportService.TemplateFilename);
        Assert.Equal("My Value Stream", map.Title);
        Assert.Equal(460, map.CustomerDemandPerDay);
        Assert.Equal(60, map.TaktTime);
        Assert.Equal(10, map.Elements.Count);
        Assert.Equal(10, map.Connections.Count);
        var stamping = map.Elements.Single(e => e.Name == "Stamping");
        Assert.Equal(1, stamping.Metrics.CycleTime);
        Assert.Equal(3600, stamping.Metrics.ChangeoverTime);
        Assert.Equal("2 weeks", stamping.Metrics.Epex);
        var supplier = map.Elements.Single(e => e.Kind == ElementKind.Supplier);
        Assert.Equal((140d, 140d), (supplier.X, supplier.Y));
        Assert.Equal(6, map.Connections.Count(c => c.Kind == ConnectionKind.Push));
        Assert.Equal("Orders", map.Connections.Single(c => c.Kind == ConnectionKind.ElectronicInfo).Label);
        Assert.Equal(new[] { "Coils", "Stamping", "Stamped", "Welding", "Welded", "Assembly", "Finished" }, map.TimelineElements.Select(e => e.Name));
    }

    [Fact]
    public void FlatTableAutoChains()
    {
        var map = Import("Name,Type,C/T (s),Inventory (pcs)\nVendor,Supplier,,\nCut,Process,20,\nWIP,Inventory,,300\nWeld,Process,35,\nClient,Customer,,\n", "flat.csv");
        Assert.Equal("flat", map.Title);
        Assert.Equal(5, map.Elements.Count);
        Assert.Equal(4, map.Connections.Count);
        Assert.Equal(2, map.Connections.Count(c => c.Kind == ConnectionKind.Push));
    }

    [Fact]
    public void EuropeanSemicolonCsv()
    {
        var map = Import("[Map]\nTitle;Linea Staffe\nCustomer Demand (pcs/day);920\nAvailable Time (min/day);450,5\n\n[Elements]\nName;Type;Cycle Time (s);Uptime (%);X;Y\nTaglio;Process;12,5;87,5;300;500\nPiegatura;Process;28;100;;\n");
        Assert.Equal("Linea Staffe", map.Title);
        Assert.Equal(450.5 * 60, map.AvailableTimePerDay, 3);
        var taglio = map.Elements.Single(e => e.Name == "Taglio");
        Assert.Equal(12.5, taglio.Metrics.CycleTime);
        Assert.Equal((300d, 500d), (taglio.X, taglio.Y));
        Assert.Equal(560, map.Elements.Single(e => e.Name == "Piegatura").Y);
        Assert.Single(map.Connections);
    }

    [Fact]
    public void OwnCsvExportRoundTrips()
    {
        var store = new MapStore(Path.Combine(Path.GetTempPath(), "vsm-tests-" + Guid.NewGuid()));
        var sample = store.CreateSampleMap();
        var imported = Import(Exports.MapCsv(sample), "Stamping.csv");
        Assert.Equal(sample.TimelineElements.Select(e => e.Name), imported.Elements.Select(e => e.Name));
        Assert.Equal(2300, imported.Elements.Single(e => e.Name == "Coils").Metrics.InventoryQty);
    }

    [Fact]
    public void UnknownTypeAndEndpointThrow()
    {
        var ex = Assert.Throws<MapImportException>(() => Import("Name,Type\nCut,Banana\n"));
        Assert.Contains("Banana", ex.Message);
        Assert.Throws<MapImportException>(() => Import("[Elements]\nName,Type\nCut,Process\n[Connections]\nFrom,To,Flow Type\nCut,Nowhere,Push\n"));
        Assert.Throws<MapImportException>(() => Import("hello\n"));
    }

    [Fact]
    public void ExcelWorkbookImports()
    {
        var data = File.ReadAllBytes(Fixture("ImportFixture.xlsx"));
        var sheets = XlsxReader.Sheets(data);
        Assert.Equal(new[] { "Map", "Elements", "Connections" }, sheets.Select(s => s.Name));
        Assert.Equal("12.5", sheets[1].Rows[3][2]);

        var map = MapImportService.ImportMap(data, "ImportFixture.xlsx");
        Assert.Equal("Fixture Stream", map.Title);
        Assert.Equal(MapState.Future, map.State);
        Assert.Equal(920, map.CustomerDemandPerDay);
        Assert.Equal(7, map.Elements.Count);
        var cutting = map.Elements.Single(e => e.Name == "Cutting");
        Assert.Equal(12.5, cutting.Metrics.CycleTime);
        Assert.Equal(300, cutting.Metrics.ChangeoverTime);
        Assert.Equal("Laser", cutting.Note);
        Assert.Equal(ElementKind.Supermarket, map.Elements.Single(e => e.Name == "Cut parts").Kind);
        Assert.Equal(7, map.Connections.Count);
        Assert.Contains(map.Connections, c => c.Kind == ConnectionKind.Withdrawal);
        Assert.Equal("Orders", map.Connections.Single(c => c.Kind == ConnectionKind.ElectronicInfo).Label);
    }

    [Fact]
    public void VisioDrawingImports()
    {
        var data = File.ReadAllBytes(Fixture("ImportFixture.vsdx"));
        Assert.True(VisioImporter.IsVisio(data));
        Assert.False(VisioImporter.IsVisio(File.ReadAllBytes(Fixture("ImportFixture.xlsx"))));

        var map = MapImportService.ImportMap(data, "ImportFixture.vsdx");
        Assert.Equal("Current State", map.Title);
        Assert.Equal(920, map.CustomerDemandPerDay);
        Assert.Equal(8, map.Elements.Count);
        Assert.Equal(new[] { ElementKind.Supplier, ElementKind.Customer, ElementKind.Inventory, ElementKind.Process, ElementKind.Supermarket, ElementKind.Process, ElementKind.TruckShipment, ElementKind.KaizenBurst },
            map.Elements.Select(e => e.Kind));
        var supplier = map.Elements.Single(e => e.Kind == ElementKind.Supplier);
        Assert.Equal("Acme Steel", supplier.Name);
        Assert.Equal("Weekly", supplier.Metrics.Frequency);
        var cutting = map.Elements.Single(e => e.Name == "Cutting");
        Assert.Equal(12.5, cutting.Metrics.CycleTime);
        Assert.Equal(300, cutting.Metrics.ChangeoverTime);
        Assert.Equal(90, cutting.Metrics.UptimePercent);
        Assert.Equal(1, cutting.Metrics.Operators);
        Assert.Equal(2.5, cutting.Metrics.ScrapPercent);
        Assert.Equal(2, map.Elements.Single(e => e.Name == "Bending").Metrics.Operators);
        Assert.Equal("Daily", map.Elements.Single(e => e.Kind == ElementKind.TruckShipment).Metrics.Frequency);
        Assert.Equal("Reduce C/O", map.Elements.Single(e => e.Kind == ElementKind.KaizenBurst).Name);
        var raw = map.Elements.Single(e => e.Kind == ElementKind.Inventory);
        Assert.True(supplier.Y < raw.Y);
        Assert.True(supplier.X < raw.X && raw.X < cutting.X);
        Assert.Equal(7, map.Connections.Count);
        var market = map.Elements.Single(e => e.Kind == ElementKind.Supermarket);
        var bending = map.Elements.Single(e => e.Name == "Bending");
        Assert.Equal(ConnectionKind.Withdrawal, map.Connections.Single(c => c.FromId == market.Id && c.ToId == bending.Id).Kind);
        Assert.Equal(ConnectionKind.Push, map.Connections.Single(c => c.FromId == raw.Id && c.ToId == cutting.Id).Kind); // glued to a group child
        Assert.Equal("Orders", map.Connections.Single(c => c.Kind == ConnectionKind.ElectronicInfo).Label);
    }

    [Fact]
    public void VisioTextParsesMetrics()
    {
        var t = new VisioText("Welding\nC/T = 39 s\nC/O = 10 min\nUptime 85%\n1 operator\nScrap: 2 %\nEPE 2 weeks");
        Assert.Equal("Welding", t.Name);
        Assert.Equal(39, t.Metrics.CycleTime);
        Assert.Equal(600, t.Metrics.Changeover);
        Assert.Equal(85, t.Metrics.Uptime);
        Assert.Equal(1, t.Metrics.Operators);
        Assert.Equal("2 weeks", t.Metrics.Epe);
        Assert.Null(new VisioText("Product 5").Metrics.CycleTime);
        Assert.Equal("Reduce C/O", new VisioText("Reduce C/O").Name);
        Assert.Equal(920, new VisioText("Plant B\n920 pcs/day").DemandPerDay);
        Assert.Equal("Daily", new VisioText("Daily").Frequency);
    }
}

public class SimulationTests
{
    /// <summary>Supplier → Raw → P1 → WIP → P2 → Customer, takt 60 s, 8 h/day.</summary>
    private static ValueStreamMap Line(double ct1 = 30, double ct2 = 40, double raw = 5000, double wip = 0, Action<ValueStreamMap>? configure = null)
    {
        var map = new ValueStreamMap("Line") { CustomerDemandPerDay = 480, AvailableTimePerDay = 8 * 3600 };
        var supplier = new VsmElement(ElementKind.Supplier, 100, 100, "Supplier");
        var rawStock = new VsmElement(ElementKind.Inventory, 200, 500, "Raw"); rawStock.Metrics.InventoryQty = raw;
        var p1 = new VsmElement(ElementKind.Process, 400, 500, "P1"); p1.Metrics.CycleTime = ct1;
        var wipStock = new VsmElement(ElementKind.Inventory, 600, 500, "WIP"); wipStock.Metrics.InventoryQty = wip;
        var p2 = new VsmElement(ElementKind.Process, 800, 500, "P2"); p2.Metrics.CycleTime = ct2;
        var customer = new VsmElement(ElementKind.Customer, 1000, 100, "Customer");
        map.Elements.AddRange(new[] { supplier, rawStock, p1, wipStock, p2, customer });
        map.Connections.AddRange(new[]
        {
            new VsmConnection(ConnectionKind.MaterialFlow, supplier.Id, rawStock.Id),
            new VsmConnection(ConnectionKind.Push, rawStock.Id, p1.Id),
            new VsmConnection(ConnectionKind.Push, p1.Id, wipStock.Id),
            new VsmConnection(ConnectionKind.Push, wipStock.Id, p2.Id),
            new VsmConnection(ConnectionKind.MaterialFlow, p2.Id, customer.Id),
        });
        configure?.Invoke(map);
        return map;
    }

    private static FlowSimulator.Node Node(FlowSimulator sim, string name) => sim.Nodes.First(n => n.Element.Name == name);
    private static VsmElement El(ValueStreamMap map, string name) => map.Elements.First(e => e.Name == name);
    private static ValueStreamMap Sample() => new MapStore(Path.Combine(Path.GetTempPath(), "vsm-tests-" + Guid.NewGuid())).CreateSampleMap();

    [Fact]
    public void ResultDoesNotDependOnPlaybackSpeedOrFrameRate()
    {
        var map = Line();
        var results = new List<double[]>();
        foreach (var (speed, frame) in new[] { (0.5, 1.0 / 60), (1.0, 1.0 / 60), (2.0, 1.0 / 30), (5.0, 1.0 / 20), (25.0, 0.2) })
        {
            var sim = new FlowSimulator(map);
            for (int i = 0; i < 2_000_000 && !sim.IsFinished; i++) sim.Advance(frame, speed);
            results.Add(new[] { sim.Shipped, Node(sim, "WIP").Queue, Node(sim, "Raw").Queue, Node(sim, "P1").Completed });
        }
        var direct = new FlowSimulator(map);
        direct.RunToEnd();
        results.Add(new[] { direct.Shipped, Node(direct, "WIP").Queue, Node(direct, "Raw").Queue, Node(direct, "P1").Completed });
        Assert.All(results, r => Assert.Equal(results[0], r));
        Assert.True(results[0][0] > 400);
    }

    [Fact]
    public void SampleMapMatchesAppleAppAtEverySpeed()
    {
        var map = Sample();
        var shipped = new List<double>();
        foreach (var speed in new[] { 1.0, 2.0, 5.0 })
        {
            var sim = new FlowSimulator(map);
            while (!sim.IsFinished) sim.Advance(1.0 / 60, speed);
            shipped.Add(sim.Shipped);
        }
        Assert.Single(shipped.Distinct());
        Assert.InRange(shipped[0], 458, 460);
        var s = new FlowSimulator(map);
        for (int i = 0; i < 550; i++) s.Advance(1.0 / 30.0, 5);
        var summary = s.GetSummary();
        Assert.Equal("Stamped", summary.Accumulations[0].Element.Name);
        Assert.Equal(new[] { "Assembly" }, summary.Constraints.Select(c => c.Element.Name));
        Assert.Equal(new[] { "Stamping", "Welding", "Assembly" }, summary.Utilization.Select(u => u.Element.Name));
        var csv = Exports.FlowSummaryCsv(summary, map.Title);
        Assert.StartsWith("Section,Item,Value,Detail", csv);
        Assert.Contains("Constraint,Assembly,", csv);
        Assert.Contains("Utilization,Welding,", csv);
        Assert.True(s.Tokens.Count <= 300);
    }

    [Fact]
    public void CalendarFinishSpansShiftsAndWeekends()
    {
        var cal = new WorkCalendar(8, 5);
        Assert.True(cal.IsOpen(0));
        Assert.False(cal.IsOpen(8 * 3600));
        Assert.Equal(86_400, cal.NextOpen(9 * 3600));
        Assert.Equal(7 * 86_400, cal.NextOpen(4 * 86_400 + 9 * 3600));
        Assert.Equal(86_400 + 3600, cal.Finish(7 * 3600, 2 * 3600));
        Assert.Equal(100, cal.Finish(0, 100));
    }

    [Fact]
    public void ShorterShiftProducesLess()
    {
        var a = new FlowSimulator(Line(30, 30, configure: m => El(m, "P1").Metrics.HoursPerDay = 4));
        var b = new FlowSimulator(Line(30, 30));
        a.RunToEnd(); b.RunToEnd();
        Assert.InRange(Node(b, "P1").Completed, 959, 961);
        Assert.InRange(Node(a, "P1").Completed, 479, 481);
        Assert.Equal(4 * 3600, Node(a, "P1").OpenTime, 0);
        Assert.Equal(8 * 3600, Node(a, "P2").OpenTime, 0);
    }

    [Fact]
    public void WeekHorizonRunsFiveWorkingDays()
    {
        var sim = new FlowSimulator(Line(), SimulationHorizon.Week);
        sim.RunToEnd();
        Assert.Equal(604_800, sim.SimTime);
        Assert.Equal(5 * 8 * 3600, sim.ActiveLength);
        Assert.InRange(sim.Shipped, 5 * 480 - 6, 5 * 480 + 6);
        Assert.Equal("1 week", sim.GetSummary().Horizon);
        Assert.Equal(1, sim.Progress, 4);
    }

    [Fact]
    public void WorkCentersMultiplyCapacity()
    {
        var one = new FlowSimulator(Line(120, 10));
        var three = new FlowSimulator(Line(120, 10, configure: m => El(m, "P1").Metrics.WorkCenters = 3));
        one.RunToEnd(); three.RunToEnd();
        Assert.InRange(Node(one, "P1").Completed, 239, 241);
        Assert.InRange(Node(three, "P1").Completed, 717, 723);
        Assert.Equal(40, new ElementMetrics { CycleTime = 120, WorkCenters = 3 }.LineCycleTime);
        Assert.True(Node(one, "P1").Load > 1);
        Assert.True(Node(three, "P1").Load < 1);
    }

    [Fact]
    public void FullStockStopsUpstreamOrIsOnlyFlagged()
    {
        var stop = new FlowSimulator(Line(10, 40, configure: m => El(m, "WIP").Metrics.MaxQuantity = 20));
        stop.RunToEnd();
        Assert.True(Node(stop, "WIP").PeakQueue <= 20);
        Assert.False(Node(stop, "WIP").OverCapacity);
        Assert.True(Node(stop, "P1").BlockedFraction > 0.5);
        Assert.False(stop.GetSummary().StockLimits[0].Exceeded);

        var flag = new FlowSimulator(Line(10, 40, configure: m => { El(m, "WIP").Metrics.MaxQuantity = 20; El(m, "WIP").Metrics.StopUpstreamWhenFull = false; }));
        flag.RunToEnd();
        Assert.True(Node(flag, "WIP").PeakQueue > 1000);
        Assert.True(Node(flag, "WIP").OverCapacity);
        Assert.Equal(0, Node(flag, "P1").BlockedFraction);
        Assert.True(flag.GetSummary().StockLimits[0].Exceeded);
    }

    [Fact]
    public void PercentageSplitRoutesFlowByShare()
    {
        var map = new ValueStreamMap("Split") { CustomerDemandPerDay = 480, AvailableTimePerDay = 8 * 3600 };
        var stock = new VsmElement(ElementKind.Inventory, 100, 300, "In"); stock.Metrics.InventoryQty = 10_000;
        var qc = new VsmElement(ElementKind.Process, 300, 300, "QC"); qc.Metrics.CycleTime = 20;
        var market = new VsmElement(ElementKind.Supermarket, 500, 200, "Supermarket");
        var rework = new VsmElement(ElementKind.Inventory, 500, 400, "Rework");
        map.Elements.AddRange(new[] { stock, qc, market, rework });
        map.Connections.Add(new VsmConnection(ConnectionKind.Push, stock.Id, qc.Id));
        map.Connections.Add(new VsmConnection(ConnectionKind.Push, qc.Id, market.Id) { SharePercent = 80 });
        map.Connections.Add(new VsmConnection(ConnectionKind.Push, qc.Id, rework.Id) { SharePercent = 20 });
        var sim = new FlowSimulator(map);
        sim.RunToEnd();
        var total = Node(sim, "QC").Completed;
        Assert.InRange(total, 1439, 1441);
        Assert.Equal(0.8, Node(sim, "Supermarket").Queue / total, 2);
        Assert.Equal(0.2, Node(sim, "Rework").Queue / total, 2);
        Assert.Equal(0.2, Node(sim, "Rework").FlowFraction, 4);

        map.Connections[2].SharePercent = null;
        map.Connections[1].SharePercent = 70;
        var sim2 = new FlowSimulator(map);
        sim2.RunToEnd();
        Assert.Equal(0.3, Node(sim2, "Rework").Queue / Node(sim2, "QC").Completed, 2);
    }

    [Fact]
    public void OnlyOneBottleneckIsFlaggedEvenWithStocksBetween()
    {
        var map = Line(50, 70, 5000, 500);
        var p0 = new VsmElement(ElementKind.Process, 150, 500, "P0"); p0.Metrics.CycleTime = 30;
        var pre = new VsmElement(ElementKind.Inventory, 120, 500, "Pre"); pre.Metrics.InventoryQty = 9000;
        map.Elements.AddRange(new[] { p0, pre });
        El(map, "Raw").Metrics.InventoryQty = 0;
        map.Connections.Add(new VsmConnection(ConnectionKind.Push, pre.Id, p0.Id));
        map.Connections.Add(new VsmConnection(ConnectionKind.Push, p0.Id, El(map, "Raw").Id));
        var sim = new FlowSimulator(map);
        sim.AdvanceBy(4 * 3600);
        Assert.Equal(2, sim.BottleneckLevel(Node(sim, "P2")));
        Assert.Equal(1, sim.BottleneckLevel(Node(sim, "P1")));
        Assert.Equal(0, sim.BottleneckLevel(Node(sim, "P0")));
        Assert.Equal(new[] { "P2" }, sim.GetSummary().Constraints.Select(c => c.Element.Name));

        var balanced = new FlowSimulator(Line(55, 55, 100));
        balanced.RunToEnd();
        Assert.Empty(balanced.GetSummary().Constraints);
    }

    [Fact]
    public void SummaryReportsUtilizationOfEveryProcess()
    {
        var sim = new FlowSimulator(Line(30, 40, 5000));
        sim.RunToEnd();
        var s = sim.GetSummary();
        Assert.Equal(new[] { "P1", "P2" }, s.Utilization.Select(u => u.Element.Name));
        Assert.Equal(1, s.Utilization[0].Utilization, 2);
        Assert.InRange(s.Utilization[0].Produced, 959, 961);
        Assert.Equal(480, s.Demand);
        var fed = new FlowSimulator(Line(30, 40, 0));
        fed.RunToEnd();
        Assert.InRange(fed.GetSummary().Utilization[0].Utilization, 0.48, 0.52);
    }

    [Fact]
    public void NewFieldsRoundTripAndOldFilesStillOpen()
    {
        var map = Line(configure: m =>
        {
            El(m, "P1").Metrics.WorkCenters = 4; El(m, "P1").Metrics.HoursPerDay = 16; El(m, "P1").Metrics.DaysPerWeek = 6;
            El(m, "WIP").Metrics.MaxQuantity = 50; El(m, "WIP").Metrics.StopUpstreamWhenFull = false;
            m.WorkingDaysPerWeek = 6; m.Connections[2].SharePercent = 80;
        });
        var json = MapJson.Serialize(map);
        Assert.Contains("\"workCenters\": 4", json);
        Assert.Contains("\"sharePercent\": 80", json);
        Assert.Contains("\"stopUpstreamWhenFull\": false", json);
        Assert.Contains("\"workingDaysPerWeek\": 6", json);
        var again = MapJson.Deserialize(json);
        Assert.Equal(16, El(again, "P1").Metrics.HoursPerDay);
        Assert.Equal(80, again.Connections[2].SharePercent);
        var old = MapJson.Deserialize(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "sample.vsmap")));
        Assert.Null(old.Elements[0].Metrics.WorkCenters);
        Assert.Null(old.WorkingDaysPerWeek);
    }
}
