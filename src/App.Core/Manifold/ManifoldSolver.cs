using App.Core.Expressions;
using App.Core.Interpolation;
using App.Core.Model;
using App.Core.Simulation;

namespace App.Core.Manifold;

/// <summary>
/// The one-dimensional manifold gas dynamics, driving both pipes forward one crank-angle
/// step at a time. Port of <c>TManifolds.Main_Prog</c> (Manifolds.pas:2654-3170) and
/// <c>MassFlow</c> (lines 414-440).
/// </summary>
/// <remarks>
/// <para>
/// Each step solves both pipes: an open end, the interior points by the method of
/// characteristics, and a valve end that is either a solid wall or one of the four flow
/// routines. Which pair runs depends on the two valve areas, giving the four combinations
/// the original spells out longhand.
/// </para>
/// <para>
/// This is the real implementation of <see cref="IManifoldSource"/>, replacing the
/// recorded fixture stage 4a was validated against.
/// </para>
/// </remarks>
public sealed class ManifoldSolver : IManifoldSource
{
    private const double MassFlowGamma = 1.3994;

    private readonly Engine _engine;
    private readonly PipeGeometry _inletPipe;
    private readonly PipeGeometry _exhaustPipe;
    private readonly ValveMotion _inletValve;
    private readonly ValveMotion _exhaustValve;

    private readonly PipeGrid _inlet;
    private readonly PipeGrid _inletNext;
    private readonly PipeGrid _exhaust;
    private readonly PipeGrid _exhaustNext;

    private readonly double _plenumPressure;
    private double _plenumTemperature;
    private readonly double _backPressure;
    private readonly double _backTemperature;

    private readonly (double Forward, double ForwardReverse, double Reverse) _inletTuning;
    private readonly (double Forward, double ForwardReverse, double Reverse) _exhaustTuning;

    private InletValveReverseBoundary.ThroatState _inletThroat;
    private InletValveReverseBoundary.ThroatState _exhaustThroat;

    private bool _started;

    /// <summary>B50: run the pipes on the gammas <c>InitVars</c> computes.</summary>
    private readonly bool _computedGammas;

    /// <summary>B54: the inlet's closed-valve interpolant uses the imposed wall velocity.</summary>
    private readonly bool _imposedWallVelocity;

    /// <summary>B55: the inlet's open end waits for density to settle too.</summary>
    private readonly bool _inletOpenEndChecksDensity;

    /// <summary>B56: both sonic solvers bracket the whole range below the throat velocity.</summary>
    private readonly bool _wholeSubsonicBracket;

    /// <summary>B59: inlet reverse flow stalls when the cylinder is at or below the throat.</summary>
    private readonly bool _inletReverseStall;

    /// <summary>B61: the exhaust reverse substitution relaxes the throat once.</summary>
    private readonly bool _exhaustReverseSingleRelaxation;

    /// <summary>B62: the exhaust reverse choke test uses the pipe's stagnation pressure.</summary>
    private readonly bool _exhaustReverseStagnationChoke;

    /// <summary>B64: the exhaust open routine probes its secant upward, as the other three do.</summary>
    private readonly bool _exhaustUpwardProbe;
    private readonly bool _exhaustReleaseLatch;

    /// <summary>B82: release an inlet inflow held only by the forward guard's pin.</summary>
    private readonly bool _inletReleaseLatch;

    /// <summary>
    /// B83: each pipe's grid with a junction at every abrupt area step, or null where the
    /// correction is off or the pipe has no step, which is the original's single even grid.
    /// </summary>
    private readonly PipeLayout? _inletLayout;

    private readonly PipeLayout? _exhaustLayout;

    /// <summary>B85: the throat velocity solves bracket from zero.</summary>
    private readonly bool _bracketFromZero;

    private readonly bool _sonicMachBracket;

    /// <summary>B93: mass through a valve over the area its boundary solved, capped at the port's.</summary>
    private readonly bool _valveFlowContinuity;

    /// <summary>B94: choked flow from the cylinder enters the pipe on its characteristic with continuity.</summary>
    private readonly bool _chokedContinuity;

    /// <summary>B84: a valve that has just opened starts from a throat at rest at cylinder pressure.</summary>
    private readonly bool _freshValveThroat;

    /// <summary>Whether the inlet valve was open on the previous step, for B84.</summary>
    private bool _inletWasOpen;

    /// <summary>B65: report the inlet valve end's temperature from the speed of sound it holds.</summary>
    private readonly bool _liveInletTemperature;

    /// <summary>
    /// The inlet and exhaust pipes' gammas: 1.3994 and 1.3 as the original hard-codes them,
    /// or under B50 the equilibrium values <c>InitVars</c> leaves in
    /// <see cref="Model.Manifolds.GammaIn"/> and <see cref="Model.Manifolds.GammaEx"/>.
    /// </summary>
    private double _inletGamma = CharacteristicSolver.InletGamma;

    private double _exhaustGamma = CharacteristicSolver.ExhaustGamma;

    /// <summary>The inlet pipe's gamma, settled at the first step.</summary>
    internal double InletGamma => _inletGamma;

    /// <summary>The exhaust pipe's gamma, settled at the first step.</summary>
    internal double ExhaustGamma => _exhaustGamma;

    /// <summary>
    /// Where the nine output files' rows go, or <see langword="null"/> to record nothing.
    /// </summary>
    /// <remarks>
    /// The original gates its writes on three conditions at once and gets the files only
    /// when a run reaches its final <b>requested</b> cycle, which a converged run never
    /// does (ISSUES.md C1 to C4). None of that is reproduced: the caller decides when to
    /// attach a recorder, and everything sent to it is written.
    /// </remarks>
    public IManifoldRecorder? Recorder { get; set; }

    /// <summary>
    /// What the interior-point iteration did not manage, counted across the whole run:
    /// capped foot searches, abandoned outer iterations and negative foot states
    /// (ISSUES.md B51-B53).
    /// </summary>
    public ManifoldDiagnostics Diagnostics { get; } = new();

    /// <param name="engine">The engine whose manifolds to solve.</param>
    /// <param name="evaluator">Evaluates the <c>.eng</c> file's expressions.</param>
    /// <param name="physics">
    /// Which corrections to apply (<c>CORRECTIONS.md</c>). Null is Legacy.
    /// </param>
    public ManifoldSolver(
        Engine engine, IExpressionEvaluator? evaluator = null, PhysicsCorrections? physics = null)
    {
        ArgumentNullException.ThrowIfNull(engine);

        _engine = engine;
        _computedGammas = physics?.IsOn(CorrectionCatalogue.ManifoldGammas) ?? false;
        _imposedWallVelocity = physics?.IsOn(CorrectionCatalogue.ClosedValveWallVelocity) ?? false;
        _inletOpenEndChecksDensity = physics?.IsOn(CorrectionCatalogue.OpenEndDensityConvergence) ?? false;
        _wholeSubsonicBracket = physics?.IsOn(CorrectionCatalogue.SonicEntranceBracket) ?? false;
        _inletReverseStall = physics?.IsOn(CorrectionCatalogue.InletReverseStall) ?? false;
        _exhaustReverseSingleRelaxation =
            physics?.IsOn(CorrectionCatalogue.ExhaustReverseSingleRelaxation) ?? false;
        _exhaustReverseStagnationChoke =
            physics?.IsOn(CorrectionCatalogue.ExhaustReverseStagnationChoke) ?? false;
        _exhaustUpwardProbe = physics?.IsOn(CorrectionCatalogue.SecantProbe) ?? false;
        _exhaustReleaseLatch = physics?.IsOn(CorrectionCatalogue.ExhaustValveLatch) ?? false;
        _inletReleaseLatch = physics?.IsOn(CorrectionCatalogue.InletValveLatch) ?? false;
        _liveInletTemperature = physics?.IsOn(CorrectionCatalogue.LiveInletTemperature) ?? false;
        _freshValveThroat = physics?.IsOn(CorrectionCatalogue.FreshValveThroat) ?? false;
        _bracketFromZero = physics?.IsOn(CorrectionCatalogue.ThroatSolveFromZero) ?? false;
        _sonicMachBracket = physics?.IsOn(CorrectionCatalogue.SonicMachBracket) ?? false;
        _valveFlowContinuity = physics?.IsOn(CorrectionCatalogue.ValveFlowContinuity) ?? false;
        _chokedContinuity = physics?.IsOn(CorrectionCatalogue.ChokedDischargeContinuity) ?? false;
        var expressions = evaluator ?? new CachingExpressionEvaluator();
        var manifold = engine.Manifold;
        var rpm = engine.Rpm;

        // B4: the pipes hold their last area past the end of the table.
        var clampArea = physics?.IsOn(CorrectionCatalogue.AreaClamp) ?? false;
        _inletPipe = new PipeGeometry(manifold.InletPipe.AreaVersusLength, clampArea);
        _exhaustPipe = new PipeGeometry(manifold.ExhaustPipe.AreaVersusLength, clampArea);
        _inletValve = ValveMotion.FromValve(manifold.InletValve);
        _exhaustValve = ValveMotion.FromValve(manifold.ExhaustValve);

        var grids = new GridSizeCalculator(expressions);
        var inletPoints = grids.InletGridSize(manifold.InletGrid.Expression, _inletPipe.Length, rpm);
        var exhaustPoints = grids.ExhaustGridSize(
            manifold.ExhaustGrid.Expression, _exhaustPipe.Length, rpm);

        _plenumPressure = expressions.Evaluate(manifold.PlenumPressureFunction.Expression, rpm);

        // Gauge kPa plus atmospheric, and the temperature raw, or under B66 converted from
        // the Celsius it is: see the notes in CycleSolver.InitialiseExhaust and ISSUES.md B66.
        var back = manifold.ExhaustBack;
        _backPressure = (LegacyInterpolation.AtSpeed(back.Rpm, back.Pressure, rpm) * 1000)
                        + engine.Atmosphere.PGas;
        _backTemperature = LegacyInterpolation.AtSpeed(back.Rpm, back.Temperature, rpm)
                           + ((physics?.IsOn(CorrectionCatalogue.ExhaustTemperatureCelsius) ?? false) ? 273.15 : 0);

        _inletTuning = (
            Forward: InletForwardTuning(manifold, expressions, rpm),
            ForwardReverse: expressions.Evaluate(manifold.InletValveForwardReverse.Expression, rpm),
            Reverse: expressions.Evaluate(manifold.InletValveReverse.Expression, rpm));

        _exhaustTuning = (
            Forward: expressions.Evaluate(manifold.ExhaustValveForward.Expression, rpm),
            ForwardReverse: expressions.Evaluate(manifold.ExhaustValveForwardReverse.Expression, rpm),
            Reverse: expressions.Evaluate(manifold.ExhaustValveReverse.Expression, rpm));

        _inlet = manifold.Inlet;
        _exhaust = manifold.Exhaust;
        _inletNext = new PipeGrid(EsaLimits.InletGridPoints);
        _exhaustNext = new PipeGrid(EsaLimits.ExhaustGridPoints);

        _inletPoints = inletPoints;
        _exhaustPoints = exhaustPoints;

        // B83: a junction at every abrupt area step. A pipe with none keeps the original's
        // grid exactly, so the correction cannot move a run on a smooth manifold.
        if (physics?.IsOn(CorrectionCatalogue.AreaJunctions) ?? false)
        {
            _inletLayout = SteppedLayout(_inletPipe, manifold.InletPipe.AreaVersusLength, inletPoints);
            _exhaustLayout = SteppedLayout(_exhaustPipe, manifold.ExhaustPipe.AreaVersusLength, exhaustPoints);
        }
    }

    private static PipeLayout? SteppedLayout(PipeGeometry pipe, ManifoldAreaTable table, int points) =>
        PipeLayout.FindSteps(table).Count == 0 ? null : PipeLayout.Build(pipe, table, points);

    /// <summary>The stretch of pipe grid point <paramref name="index"/> lies in.</summary>
    private static PipeGeometry GeometryAt(PipeLayout? layout, PipeGeometry pipe, int index) =>
        layout is null ? pipe : layout.Geometry[index];

    private readonly int _inletPoints;
    private readonly int _exhaustPoints;

    /// <summary>
    /// Delphi <c>tStep</c>: how many times inlet valve closing has come round. The
    /// manifold output files are gated on it.
    /// </summary>
    public int TimeStep { get; private set; }

    /// <summary>Gas velocity along the inlet pipe, for the field files and charts.</summary>
    public PipeGrid InletGrid => _inlet;

    /// <summary>Gas velocity along the exhaust pipe.</summary>
    public PipeGrid ExhaustGrid => _exhaust;

    /// <summary>
    /// The <c>IVF</c> constant, from the operator's <c>IVFFn</c> expression at every speed.
    /// </summary>
    /// <remarks>
    /// The original replaced the expression at or below 1000 rpm with a hard-coded line,
    /// <c>-3.66666E-05 * N + 0.725</c> (<c>Manifolds.pas:2739-2742</c>), silently
    /// overriding whatever the operator had typed. No baseline run goes that slow, so
    /// evaluating the expression throughout changes nothing that was validated. See
    /// ISSUES.md B6.
    /// </remarks>
    internal static double InletForwardTuning(
        Model.Manifolds manifold, IExpressionEvaluator expressions, double rpm) =>
        expressions.Evaluate(manifold.InletValveForward.Expression, rpm);

    private void Initialise(int inletPoints, int exhaustPoints)
    {
        _plenumTemperature = _engine.Manifold.PlenumTemperature;

        // InitVars has run by the first step, so its gammas are there to be read.
        if (_computedGammas)
        {
            _inletGamma = _engine.Manifold.GammaIn;
            _exhaustGamma = _engine.Manifold.GammaEx;
        }

        foreach (var (grid, layout, points, length, pressure, temperature, gamma) in
                 new[]
                 {
                     (_inlet, _inletLayout, inletPoints, _inletPipe.Length, _plenumPressure,
                         _plenumTemperature, _inletGamma),
                     (_inletNext, _inletLayout, inletPoints, _inletPipe.Length, _plenumPressure,
                         _plenumTemperature, _inletGamma),
                     (_exhaust, _exhaustLayout, exhaustPoints, _exhaustPipe.Length, _backPressure,
                         _backTemperature, _exhaustGamma),
                     (_exhaustNext, _exhaustLayout, exhaustPoints, _exhaustPipe.Length, _backPressure,
                         _backTemperature, _exhaustGamma),
                 })
        {
            if (layout is null)
            {
                PipeGridInitialiser.Initialise(grid, points, length, pressure, temperature, gamma);
            }
            else
            {
                PipeGridInitialiser.Initialise(grid, layout.Positions, pressure, temperature, gamma);
            }
        }

        // The throat quantities start at zero so that the first cylinder-pressure
        // correction is zero, with only the throat pressures seeded from the reservoirs.
        _inletThroat = new InletValveReverseBoundary.ThroatState(0, 0, 0, 0, _plenumPressure, 0);
        _exhaustThroat = new InletValveReverseBoundary.ThroatState(0, 0, 0, 0, _backPressure, 0);

        TimeStep = 0;
    }

    /// <inheritdoc />
    public ManifoldStep Step(in ManifoldRequest request)
    {
        var dt = 1 / (_engine.Rpm / 60 * 360) * _engine.CrankAngleStep;
        var crankAngle = request.CrankAngle;

        var inletOpen = request.InletValveArea > 0;
        var exhaustOpen = request.ExhaustValveArea > 0;

        // The first call only lays out the grid, exactly as tStep = 0 does in the
        // original: no characteristics are advanced and nothing crosses a valve.
        if (!_started)
        {
            // Everything the original does at tStep = 0, deferred to here rather than to
            // construction because the plenum temperature is not known until InitVars has
            // run - and InitVars is what sets it.
            _started = true;
            Initialise(_inletPoints, _exhaustPoints);
            return Report(0, 0, 0);
        }

        SolveInletPipe(request, dt, crankAngle, inletOpen);
        SolveExhaustPipe(request, dt, crankAngle, exhaustOpen);

        var (massIn, massOut, pressureCorrection) = inletOpen || exhaustOpen
            ? MassFlow(request, dt)
            : (0, 0, 0);

        // Inlet valve closing brings the cycle counter round.
        var inletClose = _engine.Manifold.InletValve.CloseAngle + 360;
        var exhaustOpenAngle = _engine.Manifold.ExhaustValve.OpenAngle + 360;

        if (crankAngle == inletClose)
        {
            TimeStep++;
        }

        // Through the closed period nothing crosses either valve, whatever the routines
        // above may have computed.
        if (crankAngle >= inletClose && crankAngle <= exhaustOpenAngle)
        {
            massIn = 0;
            massOut = 0;
            pressureCorrection = 0;
        }

        Recorder?.Record(new ManifoldRow(
            CrankAngle: crankAngle,
            CylinderPressure: request.CylinderPressure,
            CylinderTemperature: request.CylinderTemperature,
            CylinderVolume: request.CylinderVolume,
            MassIn: massIn,
            MassOut: massOut,
            InletPressure: _inlet.Pressure.AsMemory(0, _inlet.ActiveCount),
            InletVelocity: _inlet.Velocity.AsMemory(0, _inlet.ActiveCount),
            ExhaustPressure: _exhaust.Pressure.AsMemory(0, _exhaust.ActiveCount),
            ExhaustVelocity: _exhaust.Velocity.AsMemory(0, _exhaust.ActiveCount),
            InletPosition: _inlet.X.AsMemory(0, _inlet.ActiveCount)));

        return Report(massIn, massOut, pressureCorrection);
    }

    private ManifoldStep Report(double massIn, double massOut, double pressureCorrection)
    {
        var inletEnd = _inlet.ActiveCount - 1;

        return new ManifoldStep(
            MassIn: massIn,
            MassOut: massOut,
            PressureCorrection: pressureCorrection,
            InletPressure: _inlet.Pressure[inletEnd],
            ExhaustPressure: _exhaust.Pressure[0],
            InletVelocity: _inlet.Velocity[inletEnd],
            ExhaustVelocity: _exhaust.Velocity[0],

            // The pipe temperature arrays are written once at initialisation and never
            // again, so this is permanently the starting plenum temperature. The solver
            // carries temperature in the speed of sound it holds, and under B65 that is
            // what is reported. See ISSUES.md B65.
            InletTemperature: _liveInletTemperature
                ? _inlet.SpeedOfSound[inletEnd] * _inlet.SpeedOfSound[inletEnd] / (_inletGamma * 287)
                : _inlet.Temperature[inletEnd]);
    }

    private void SolveInletPipe(in ManifoldRequest request, double dt, double crankAngle, bool open)
    {
        var valveEnd = GeometryAt(_inletLayout, _inletPipe, _inlet.ActiveCount - 1);

        OpenEndBoundary.ApplyInlet(
            _inlet, _inletNext, GeometryAt(_inletLayout, _inletPipe, 0), dt, _plenumPressure,
            _plenumTemperature, _inletGamma, _inletOpenEndChecksDensity);

        SolveInterior(_inlet, _inletNext, _inletLayout, _inletPipe, _inletGamma, dt);

        if (open)
        {
            // B84: the throat is left where the last valve event put it while the valve is
            // shut, and the open routine's first pass resets it to the cylinder only on two
            // tests a still pipe end with IVFR = 0 passes neither of.
            if (_freshValveThroat && !_inletWasOpen)
            {
                _inletThroat = FreshThroat(_inletThroat, request.CylinderPressure);
            }

            _inletThroat = InletValveOpenBoundary.Apply(
                _inlet, _inletNext, valveEnd, _inletValve, dt,
                request.CylinderPressure, request.CylinderTemperature, crankAngle,
                _inletPipe.Area(_inletPipe.Length), request.InletValveArea,
                _inletThroat, _inletTuning, _inletGamma, _wholeSubsonicBracket, _inletReverseStall,
                _inletReleaseLatch, Diagnostics, _bracketFromZero, _chokedContinuity);
        }
        else
        {
            ClosedValveBoundary.ApplyInlet(
                _inlet, _inletNext, valveEnd, dt, gamma: _inletGamma,
                imposedWallVelocityInInterpolant: _imposedWallVelocity);

            // A shut valve passes nothing, so the throat quantities MassFlow multiplies
            // are left at whatever the last open step produced; the areas below are zero,
            // which is what actually stops the flow.
        }

        _inletWasOpen = open;

        Advance(_inlet, _inletNext);
    }

    /// <summary>
    /// The throat of a valve that has just opened: nothing yet flowing through it, at the
    /// cylinder's pressure (ISSUES.md B84). Only the flow and the pressure are reset: the
    /// speed of sound, density and discharge coefficient are left as they were.
    /// </summary>
    internal static InletValveReverseBoundary.ThroatState FreshThroat(
        InletValveReverseBoundary.ThroatState throat, double cylinderPressure) =>
        throat with { MachNumber = 0, Velocity = 0, Pressure = cylinderPressure };

    private void SolveExhaustPipe(in ManifoldRequest request, double dt, double crankAngle, bool open)
    {
        var valveEnd = GeometryAt(_exhaustLayout, _exhaustPipe, 0);

        if (open)
        {
            _exhaustThroat = ExhaustValveOpenBoundary.Apply(
                _exhaust, _exhaustNext, valveEnd, _exhaustValve, dt,
                request.CylinderPressure, request.CylinderTemperature, crankAngle,
                _exhaustPipe.Area(0), request.ExhaustValveArea,
                _exhaustThroat, _exhaustTuning, _exhaustGamma, _wholeSubsonicBracket,
                _exhaustReverseSingleRelaxation, _exhaustReverseStagnationChoke, _exhaustUpwardProbe,
                _exhaustReleaseLatch, Diagnostics, _bracketFromZero, _sonicMachBracket, _chokedContinuity);
        }
        else
        {
            ClosedValveBoundary.ApplyExhaust(_exhaust, _exhaustNext, valveEnd, dt, gamma: _exhaustGamma);
        }

        SolveInterior(_exhaust, _exhaustNext, _exhaustLayout, _exhaustPipe, _exhaustGamma, dt);

        OpenEndBoundary.ApplyExhaust(
            _exhaust, _exhaustNext, GeometryAt(_exhaustLayout, _exhaustPipe, _exhaust.ActiveCount - 1), dt,
            _backPressure, _backTemperature, _exhaustGamma);

        Advance(_exhaust, _exhaustNext);
    }

    /// <summary>
    /// Every point between the two ends: by the method of characteristics, or under B83 a
    /// junction's two faces together.
    /// </summary>
    private void SolveInterior(
        PipeGrid current, PipeGrid next, PipeLayout? layout, PipeGeometry pipe, double gamma, double dt)
    {
        var junction = 0;

        for (var i = 1; i <= current.ActiveCount - 2; i++)
        {
            if (layout is not null && junction < layout.Junctions.Count && layout.Junctions[junction] == i)
            {
                JunctionBoundary.Apply(
                    current, next, layout.Geometry[i], layout.Geometry[i + 1], gamma, dt, i, Diagnostics);
                junction++;
                i++;
                continue;
            }

            CharacteristicSolver.UpdateInteriorPoint(
                current, next, GeometryAt(layout, pipe, i), gamma, dt, i, Diagnostics);
        }
    }

    private static void Advance(PipeGrid current, PipeGrid next)
    {
        for (var i = 0; i < current.ActiveCount; i++)
        {
            current.Velocity[i] = next.Velocity[i];
            current.Pressure[i] = next.Pressure[i];
            current.Density[i] = next.Density[i];
            current.SpeedOfSound[i] = next.SpeedOfSound[i];
        }
    }

    /// <summary>
    /// Mass across each valve over the step, and the cylinder pressure correction that
    /// goes with it. Port of <c>MassFlow</c>.
    /// </summary>
    /// <remarks>
    /// Both stagnation branches in the original evaluate the same expression, because the
    /// alternatives the tests were meant to select are commented out between them
    /// (ISSUES.md B43), so only one form survives here. Note also that this runs at the
    /// inlet gamma even for the exhaust side, because <c>Main_Prog</c> passes its own
    /// 1.3994 rather than either pipe's value. Under B50 each side uses its own pipe's.
    /// </remarks>
    private (double MassIn, double MassOut, double PressureCorrection) MassFlow(
        in ManifoldRequest request, double dt)
    {
        var inletGamma = _computedGammas ? _inletGamma : MassFlowGamma;
        var exhaustGamma = _computedGammas ? _exhaustGamma : MassFlowGamma;

        // The boundaries solve continuity between the pipe end and the throat with the area
        // ratio capped at one (Manifolds.pas:490, 732, 1038, 1338), so the pipe end passes the
        // throat flow over the smaller of valve and port. Main_Prog multiplies by the whole
        // valve area (Manifolds.pas:424-426), which credits the cylinder with mass the pipe
        // never delivered once the valve's area exceeds the port's. Under B93 the mass is
        // what the boundary solved for. See ISSUES.md B93.
        var inletArea = _valveFlowContinuity
            ? Math.Min(request.InletValveArea, _inletPipe.Area(_inletPipe.Length))
            : request.InletValveArea;
        var exhaustArea = _valveFlowContinuity
            ? Math.Min(request.ExhaustValveArea, _exhaustPipe.Area(0))
            : request.ExhaustValveArea;

        var massIn = _inletThroat.Velocity * _inletThroat.Density
                     * _inletThroat.DischargeCoefficient * inletArea * dt;

        var massOut = _exhaustThroat.Velocity * _exhaustThroat.Density
                      * _exhaustThroat.DischargeCoefficient * exhaustArea * dt;

        var inletStagnation = Math.Sqrt(
            (_inletThroat.SpeedOfSound * _inletThroat.SpeedOfSound)
            + ((inletGamma - 1) / 2 * _inletThroat.Velocity * _inletThroat.Velocity));

        var exhaustStagnation = Math.Sqrt(
            (_exhaustThroat.SpeedOfSound * _exhaustThroat.SpeedOfSound)
            + ((exhaustGamma - 1) / 2 * _exhaustThroat.Velocity * _exhaustThroat.Velocity));

        var correction =
            ((inletStagnation * inletStagnation * massIn)
             - (exhaustStagnation * exhaustStagnation * massOut))
            / request.CylinderVolume;

        return (massIn, massOut, correction);
    }
}
