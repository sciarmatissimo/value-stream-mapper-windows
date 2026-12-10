// Flow animation: runs the simulator against the map and shows material
// and information moving, WIP piling up, and bottlenecks emerging.

using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using VsmCore;
using VsmCore.Simulation;

namespace VsmApp;

public sealed class FlowAnimationWindow : Window
{
    private readonly ValueStreamMap map;
    private FlowSimulator sim;
    private readonly MapCanvas canvas = new() { Interactive = false };
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly Stopwatch clock = new();
    private readonly Button playBtn = new() { Content = "❚❚ Pause", MinWidth = 90 };
    private readonly ComboBox speedBox = new() { ItemsSource = new[] { "0.5×", "1×", "2×", "5×", "10×", "25×" }, SelectedIndex = 1, Width = 84 };
    private readonly ProgressBar progress = new() { Minimum = 0, Maximum = 1, Height = 6, Width = 260 };
    private readonly TextBlock clockText = new() { FontFamily = Ui.Mono, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock shippedText = new() { Foreground = Ui.InkSecondary, FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
    private bool playing = true, summarized;
    private readonly double[] speeds = { 0.5, 1, 2, 5, 10, 25 };
    private readonly ComboBox horizonBox = new() { ItemsSource = new[] { "1 day", "1 week" }, SelectedIndex = 0, Width = 96 };
    private readonly TextBlock scaleText = new() { Foreground = Ui.InkSecondary, FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
    private SimulationHorizon HorizonChoice => horizonBox.SelectedIndex == 1 ? SimulationHorizon.Week : SimulationHorizon.Day;

    public FlowAnimationWindow(ValueStreamMap map)
    {
        this.map = map;
        sim = new FlowSimulator(map);
        Title = "Flow Animation — " + map.Title;
        Width = 1100; Height = 720;
        canvas.Map = map; canvas.Simulator = sim;

        var top = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14, Margin = new Thickness(12, 8), HorizontalAlignment = HorizontalAlignment.Center };
        top.Children.Add(Legend(Ui.Material, "Material"));
        top.Children.Add(Legend(Ui.Info, "Information"));
        if (sim.TaktIsEstimated) top.Children.Add(new TextBlock { Text = "Takt estimated — set demand in Map Settings", Foreground = Ui.Material, FontSize = 11, VerticalAlignment = VerticalAlignment.Center });
        top.Children.Add(progress);
        DockPanel.SetDock(top, Dock.Top);

        var bottom = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(12, 8) };
        playBtn.Click += (_, _) => { playing = !playing; playBtn.Content = playing ? "❚❚ Pause" : "▶ Play"; clock.Restart(); };
        var restart = new Button { Content = "↺ Restart" };
        restart.Click += (_, _) => Restart();
        horizonBox.SelectionChanged += (_, _) => Restart();
        var toEnd = new Button { Content = "⏭ Run to End" };
        toEnd.Click += (_, _) => { sim.RunToEnd(); playing = false; playBtn.Content = "▶ Play"; summarized = true; canvas.InvalidateVisual(); new FlowSummaryWindow(sim.GetSummary(), map.Title, sim.TaktIsEstimated).Show(this); };
        var summary = new Button { Content = "📋 Summary" };
        summary.Click += (_, _) => { playing = false; playBtn.Content = "▶ Play"; new FlowSummaryWindow(sim.GetSummary(), map.Title, sim.TaktIsEstimated).Show(this); };
        bottom.Children.Add(playBtn); bottom.Children.Add(restart); bottom.Children.Add(toEnd);
        bottom.Children.Add(new TextBlock { Text = "Horizon", VerticalAlignment = VerticalAlignment.Center }); bottom.Children.Add(horizonBox);
        bottom.Children.Add(new TextBlock { Text = "Speed", VerticalAlignment = VerticalAlignment.Center }); bottom.Children.Add(speedBox);
        bottom.Children.Add(clockText); bottom.Children.Add(shippedText); bottom.Children.Add(scaleText);
        bottom.Children.Add(summary);
        bottom.Children.Add(new Button { Content = "⊡ Fit", Command = new RelayCommand(() => canvas.ZoomToFit()) });
        DockPanel.SetDock(bottom, Dock.Bottom);

        Content = new DockPanel { Children = { top, bottom, canvas } };
        timer.Tick += (_, _) => Tick();
        Opened += (_, _) => { Dispatcher.UIThread.Post(() => canvas.ZoomToFit(), DispatcherPriority.Background); clock.Start(); timer.Start(); };
        Closed += (_, _) => timer.Stop();
    }

    private static Control Legend(IBrush brush, string text) =>
        new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center, Children = { new Border { Width = 10, Height = 10, CornerRadius = new CornerRadius(5), Background = brush, VerticalAlignment = VerticalAlignment.Center }, new TextBlock { Text = text, FontSize = 11, VerticalAlignment = VerticalAlignment.Center } } };

    /// <summary>Advances the simulation by a fixed amount of real time (used by tests).</summary>
    private void Restart()
    {
        sim = new FlowSimulator(map, HorizonChoice);
        canvas.Simulator = sim; summarized = false; playing = true; playBtn.Content = "❚❚ Pause";
        clock.Restart(); canvas.InvalidateVisual();
    }

    public void SelectWeekHorizon() => horizonBox.SelectedIndex = 1;

    public void Step(double realSeconds, double speed = 1)
    {
        sim.Advance(realSeconds, speed);
        progress.Value = sim.Progress;
        canvas.InvalidateVisual();
    }

    public FlowSimulator Simulator => sim;
    public MapCanvas Canvas => canvas;
    public FlowSummaryWindow OpenSummary() { var w = new FlowSummaryWindow(sim.GetSummary(), map.Title, sim.TaktIsEstimated); w.Show(this); return w; }

    private void Tick()
    {
        var dt = clock.Elapsed.TotalSeconds; clock.Restart();
        if (playing) sim.Advance(dt, speeds[Math.Max(speedBox.SelectedIndex, 0)]);
        progress.Value = sim.Progress;
        var s = (int)sim.SimTime;
        clockText.Text = $"Day {s / 86400 + 1} · {(s % 86400) / 3600:00}:{(s % 3600) / 60:00} h";
        scaleText.Text = $"1 s = {sim.SimPerReal * speeds[Math.Max(speedBox.SelectedIndex, 0)] / 60:0.0} min of work · idle hours are skipped";
        shippedText.Text = $"Shipped {(int)sim.Shipped}";
        canvas.InvalidateVisual();
        if (sim.IsFinished && !summarized)
        {
            summarized = true; playing = false; playBtn.Content = "▶ Play";
            new FlowSummaryWindow(sim.GetSummary(), map.Title, sim.TaktIsEstimated).Show(this);
        }
    }
}

public sealed class FlowSummaryWindow : Window
{
    public FlowSummaryWindow(FlowSimulator.Summary s, string mapTitle, bool taktIsEstimated)
    {
        Title = "Flow Summary";
        Width = 600; Height = 760;
        var panel = new StackPanel { Margin = new Thickness(20), Spacing = 10 };
        panel.Children.Add(new TextBlock { Text = "Flow Summary", FontSize = 20, FontWeight = FontWeight.Bold });
        panel.Children.Add(new TextBlock { Text = mapTitle, Foreground = Ui.InkSecondary });

        panel.Children.Add(Section("Throughput"));
        panel.Children.Add(Row("Shipped", $"{(int)s.Shipped} of {(int)s.Demand} demanded"));
        panel.Children.Add(Row("Horizon", s.Horizon));
        panel.Children.Add(Row("Simulated time", $"{s.SimTime / 3600:0.0} h"));
        panel.Children.Add(Row("Takt" + (taktIsEstimated ? " (estimated)" : ""), VsmFormat.Seconds(s.Takt)));
        if (s.Demand > 0) panel.Children.Add(Row("Demand coverage", $"{s.Shipped / s.Demand * 100:0} %", s.Shipped / s.Demand < 0.95 ? Ui.Danger : Ui.Success));

        panel.Children.Add(Section("Where material accumulated"));
        if (s.Accumulations.Count == 0) panel.Children.Add(Muted("No significant accumulation — flow kept pace with demand."));
        foreach (var a in s.Accumulations) panel.Children.Add(Entry(a.Element.Name, $"Grew by {(int)a.Delta} pcs (now {(int)a.Final}, peak {(int)a.Peak})", Ui.Ink));

        panel.Children.Add(Section("Machine utilization"));
        if (s.Utilization.Count == 0) panel.Children.Add(Muted("No processes on the material path."));
        foreach (var u in s.Utilization)
        {
            var bar = new ProgressBar { Minimum = 0, Maximum = 1, Value = Math.Min(u.Utilization, 1), Height = 6, Foreground = u.Utilization > 0.95 ? Ui.Danger : Ui.Success };
            panel.Children.Add(new StackPanel
            {
                Spacing = 2,
                Children =
                {
                    Row(u.Element.Name, $"{Math.Round(u.Utilization * 100)} %", u.Utilization > 0.95 ? Ui.Danger : Ui.Ink),
                    bar,
                    new TextBlock { Text = $"{u.WorkCenters} work center{(u.WorkCenters == 1 ? "" : "s")} · C/T {VsmFormat.Seconds(u.LineCycle)} · waiting {Math.Round(u.Waiting * 100)} % · blocked {Math.Round(u.Blocked * 100)} % · {(int)u.Produced} pcs", FontSize = 11, Foreground = Ui.InkSecondary },
                },
            });
        }
        if (s.StockLimits.Count > 0)
        {
            panel.Children.Add(Section("Stock limits"));
            foreach (var l in s.StockLimits) panel.Children.Add(Row(l.Element.Name, $"peak {(int)l.Peak} of max {(int)l.Capacity}" + (l.Exceeded ? " — exceeded" : ""), l.Exceeded ? Ui.Danger : null));
        }

        panel.Children.Add(Section("Constraint processes"));
        if (s.Constraints.Count == 0) panel.Children.Add(Muted("No bottleneck emerged: every process can carry its share of the flow."));
        foreach (var c in s.Constraints) panel.Children.Add(Entry("⚠ " + c.Element.Name, $"Bottleneck: effective cycle {VsmFormat.Seconds(c.Interval)} vs takt {VsmFormat.Seconds(s.Takt)} · load {Math.Round(c.Load * 100)} % of capacity · {(int)(c.Utilization * 100)} % busy · +{(int)c.UpstreamGrowth} pcs upstream", Ui.Danger));

        if (s.StarvedSteps.Count > 0)
        {
            panel.Children.Add(Section("Waiting for material"));
            foreach (var st in s.StarvedSteps) panel.Children.Add(Entry(st.Element.Name, $"Idle waiting for material {(int)(st.Fraction * 100)} % of the time", Ui.Info));
        }

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 12, 0, 0) };
        var pdf = new Button { Content = "⇩ Download PDF Report" };
        pdf.Click += async (_, _) =>
        {
            var path = await Dialogs.SaveFile(this, "Save report", Exports.SafeName(mapTitle) + " — Flow Summary", "pdf", "PDF report");
            if (path != null) { try { ExportService.FlowSummaryPdf(s, mapTitle, taktIsEstimated, path); } catch (Exception ex) { await Dialogs.Message(this, "Export failed", ex.Message); } }
        };
        var csv = new Button { Content = "⇩ Download CSV" };
        csv.Click += async (_, _) =>
        {
            var path = await Dialogs.SaveFile(this, "Save summary", Exports.SafeName(mapTitle) + " — Flow Summary", "csv", "CSV file");
            if (path != null) await File.WriteAllTextAsync(path, Exports.FlowSummaryCsv(s, mapTitle));
        };
        var close = new Button { Content = "Done", IsDefault = true };
        close.Click += (_, _) => Close();
        buttons.Children.Add(pdf); buttons.Children.Add(csv); buttons.Children.Add(close);
        panel.Children.Add(buttons);
        Content = new ScrollViewer { Content = panel };
    }

    private static TextBlock Section(string t) => new() { Text = t, FontWeight = FontWeight.Bold, FontSize = 13, Margin = new Thickness(0, 8, 0, 0) };
    private static TextBlock Muted(string t) => new() { Text = t, Foreground = Ui.InkSecondary, TextWrapping = TextWrapping.Wrap };
    private static Control Row(string k, string v, IBrush? color = null) =>
        new DockPanel { Children = { new TextBlock { Text = v, Foreground = color ?? Ui.InkSecondary, [DockPanel.DockProperty] = Dock.Right }, new TextBlock { Text = k } } };
    private static Control Entry(string title, string detail, IBrush color) =>
        new StackPanel { Children = { new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, Foreground = color }, new TextBlock { Text = detail, FontSize = 11, Foreground = Ui.InkSecondary, TextWrapping = TextWrapping.Wrap } } };
}

internal sealed class RelayCommand : System.Windows.Input.ICommand
{
    private readonly Action action;
    public RelayCommand(Action action) => this.action = action;
    public event EventHandler? CanExecuteChanged { add { } remove { } }
    public bool CanExecute(object? parameter) => true;
    public void Execute(object? parameter) => action();
}
