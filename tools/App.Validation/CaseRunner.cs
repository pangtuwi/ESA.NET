using System.Collections.Concurrent;
using App.Core.Expressions;
using App.Core.Manifold;
using App.Core.Model;
using App.Core.Simulation;
using App.Persistence;
using App.Persistence.Tables;

namespace App.Validation;

/// <summary>One grid row's outcome.</summary>
/// <param name="Spark">The grid's spark advance, °BTDC, where it sets one.</param>
/// <param name="Trace">Inlet pressure at the series' station through the last cycle, in bar, where asked for.</param>
/// <param name="AirFlowKgH">
/// Air through the engine: the fuel flow times lambda times the AFRatio, as the measured air flow is
/// taken from the test sheets' fuel flow and lambda (validation/tools/extract_tests.py).
/// </param>
internal sealed record RowResult(
    int Row,
    double Speed,
    double? Spark,
    double Torque,
    double PowerKw,
    string? Failure,
    IReadOnlyList<Point>? Trace,
    TimeSpan Elapsed,
    double AirFlowKgH = double.NaN);

/// <summary>
/// Runs the grids the suite names, every row from a freshly loaded engine through
/// <see cref="MultiRunner.RunRow"/>, which is what the application's multi-run does.
/// Rows are independent, so they run in parallel.
/// </summary>
internal sealed class CaseRunner(string casesDirectory, PhysicsCorrections physics, IProgress<string> log)
{
    private static EngineLoader Loader() => new(
        new EngineDefinitionStore(),
        new CamProfileReader(),
        new SpeedKeyedTableReader(),
        new WallTemperatureTableReader(),
        new ExhaustBackPressureTableReader(),
        new ManifoldAreaTableStore(),
        new DischargeCoefficientTableStore());

    /// <summary>Runs each (case, grid) once, whatever number of series share it.</summary>
    /// <param name="traced">
    /// The (case, grid) pairs whose rows record the inlet pressure trace, each with how far upstream
    /// of the valve, metres.
    /// </param>
    public IReadOnlyDictionary<(string Case, string Grid), IReadOnlyList<RowResult>> Run(
        IEnumerable<(string Case, string Grid)> grids, IReadOnlyDictionary<(string Case, string Grid), double> traced)
    {
        var jobs = new List<(string Case, string Grid, string Engine, MultiRunGrid Table, int Row)>();

        foreach (var (caseName, grid) in grids.Distinct())
        {
            var folder = Path.Combine(casesDirectory, caseName);
            var engine = Directory.GetFiles(folder, "*.eng").Single();
            var table = new MultiRunGridStore().Read(Path.Combine(folder, grid + ".msr")).Grid;

            for (var row = 0; row < table.RunCount; row++)
            {
                jobs.Add((caseName, grid, engine, table, row));
            }
        }

        var results = new ConcurrentDictionary<(string, string), ConcurrentBag<RowResult>>();
        var done = 0;

        Parallel.ForEach(
            jobs,
            new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount },
            job =>
            {
                var recorder = traced.TryGetValue((job.Case, job.Grid), out var upstream)
                    ? new StationRecorder(upstream)
                    : null;
                var result = RunRow(job.Engine, job.Table, job.Row, recorder);

                results.GetOrAdd((job.Case, job.Grid), _ => []).Add(result);

                var n = Interlocked.Increment(ref done);
                log.Report(FormattableString.Invariant(
                    $"[{n,3}/{jobs.Count}] {job.Case}/{job.Grid} row {job.Row + 1}: {result.Speed:F0} rpm, ")
                    + (result.Failure is null
                        ? FormattableString.Invariant($"{result.Torque:F1} Nm, {result.Elapsed.TotalSeconds:F1} s")
                        : "FAILED: " + result.Failure));
            });

        return results.ToDictionary(
            r => r.Key,
            r => (IReadOnlyList<RowResult>)[.. r.Value.OrderBy(x => x.Row)]);
    }

    private RowResult RunRow(string engine, MultiRunGrid table, int row, StationRecorder? recorder)
    {
        var settings = new SimulationSettings
        {
            CycleCount = (int)(table.Cycles(row) ?? 8),
            OneZoneCycleCount = 1,
            MassBalance = 1,
            Physics = physics.Clone(),
        };

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var runner = new MultiRunner(Loader(), new SimulationRunner(new CachingExpressionEvaluator()));
        var result = runner.RunRow(engine, table, row, settings, manifoldRecorder: recorder);
        var spark = table.Number(row, 12);

        return result.Result is { } run
            ? new RowResult(row, result.Speed, spark, run.Engine.Torque, run.Engine.BrakePower / 1000,
                null, recorder?.Trace, clock.Elapsed,
                run.Engine.FuelMassFlow * run.Engine.Cylinder.Fuel.Lambda * run.Engine.Cylinder.Fuel.AFRatio)
            : new RowResult(row, result.Speed, spark, double.NaN, double.NaN,
                result.Failure ?? "failed", null, clock.Elapsed);
    }

    /// <summary>
    /// Keeps the inlet pressure a given distance upstream of the valve through the last cycle
    /// run, interpolated linearly between the grid points either side. At zero it is the valve
    /// end, the last grid point, the point <c>ManifoldSolver.Report</c> hands the cylinder.
    /// </summary>
    /// <param name="upstream">How far upstream of the valve, metres.</param>
    private sealed class StationRecorder(double upstream) : IManifoldRecorder
    {
        private readonly List<Point> _rows = [];

        public IReadOnlyList<Point> Trace => [.. _rows];

        public void Record(in ManifoldRow row)
        {
            var pressure = row.InletPressure.Span;
            var x = row.InletPosition.Span;

            if (upstream <= 0 || x.Length != pressure.Length)
            {
                _rows.Add(new Point(row.CrankAngle, pressure[^1] / 1e5));
                return;
            }

            var at = Math.Max(x[0], x[^1] - upstream);
            var i = 1;

            while (i < x.Length - 1 && x[i] < at)
            {
                i++;
            }

            var span = x[i] - x[i - 1];
            var weight = span > 0 ? (at - x[i - 1]) / span : 1;
            _rows.Add(new Point(row.CrankAngle, (pressure[i - 1] + (weight * (pressure[i] - pressure[i - 1]))) / 1e5));
        }

        public void Reset() => _rows.Clear();
    }
}
