# Thesis validation suite

Re-runs the dynamometer correlations of the thesis (`legacy/Thesis 02-11-11_03.pdf`,
sections 6.4 to 6.6, Figures 6.5 to 6.15) on the current ESA.NET physics, so a change to
the simulation can be judged against the engines on the test bed and not only against
the original program. `ThesisCorrelationTests` gates one of these figures, 6.12; this
suite covers all ten and draws them as the thesis did.

| Path | What it is |
|---|---|
| `suite.json` | Figures, series, the case and grid behind each series, axes, assumptions |
| `cases/<Case>/` | One engine configuration: its `.eng`, every side file it names, and `.msr` grids of run points |
| `../data/thesis/figures/` | What the thesis plotted: measured and 2002-model series per figure (`data/thesis/README.md`) |
| `tools/build_cases.py` | Writes `cases/` from the legacy files |
| `tools/digitise_thesis.py` | Writes `data/thesis/figures/` from the PDF |
| `../data/thesis/tests/` | The test sheets and 2002 model runs in the source workbooks, for the channels beyond torque |
| `tools/extract_tests.py` | Writes `data/thesis/tests/` from the workbooks |

The scripts are deterministic: re-running them must leave `git status` clean. They need
Python 3, `pypdf` and poppler's `pdftotext` (`extract_tests.py`: `xlrd` 1.2, which reads
`.xls`), and only when a source changes.
`tests/App.Tests/ThesisSuiteTests.cs` checks without running a simulation that every case
loads with every side file resolved, that every grid reads, and that every series in
`suite.json` names data that exists.

## Running the suite

```bash
dotnet run --project tools/App.Validation -c Release -- [options]
```

| Option | Effect |
|---|---|
| `--mode corrected` / `--mode legacy` | Physics mode. Corrected is the default; Legacy is for diagnosis |
| `--set B4=1` | Override one correction, as in `ESA.ini` (repeatable) |
| `--figure 6.12` | Run only one figure (repeatable) |
| `--previous <dir>` | Compare with an earlier report folder: dotted curves on every chart, plus a change-in-rms column |
| `--out <dir>` | Output folder. The default is `validation-reports/<date>_<time>_<mode>`, which git ignores |

A full run takes about half a minute. Grid rows run in parallel, and a row that fails is
reported rather than aborting the run. The folder holds:

- **`report.html`**: one self-contained page. It opens with the commit, its dirty flag,
  the mode and the corrections. A summary table follows, then one section per figure with
  the chart drawn after the thesis figure, the comparison, the runs that did not finish, a
  data table, and the assumptions that figure rests on.
- **`results.csv`**: every simulated point, as `figure,series,x,y`.
- **`failures.csv`**: every run that did not finish, with its message.
- **`run.json`**: what was run and when. `--previous` reads it along with `results.csv`.

The charts mark where each curve came from. Crosses in the series colour are the dynamometer, drawn over everything else, a dashed line with
open squares is the thesis's 2002 model, a solid line is ESA.NET now, and a dotted line
is the previous run. Colour marks the series. Each comparison is the rms and the bias of
one curve against another, taken at the reference curve's own points, in percent of the
reference (bar for Figure 6.8, Nm for Figure 6.11). A simulated curve is interpolated
only across gaps under 1.6 times its median point spacing, so a failed row leaves a gap
instead of a line drawn through it. Figures 6.10 and 6.12 are compared from 2500 rpm up,
as the thesis does.

Reproducing `ThesisCorrelationTests` is a check that the runner is wired the same way as
that test: `--figure 6.12 --mode legacy --set B4=1` gives 5.3 % rms, a bias of -3.3 % and
151.8 Nm at 4000 rpm.

## Cases

Every file in a case is a byte copy of a legacy file, except the `.eng` of a case that
changes one value. That file is derived from its source and opens with a `;` comment
naming the source and the change. Side-file paths are left as the legacy files wrote
them; `LegacyPathResolver` finds each one beside the `.eng`.

| Case | Engine | Source | Grids | Figures |
|---|---|---|---|---|
| `Nissan_290` | Nissan Z24/NA20, 290 mm inlet | `legacy/ESA/Data/Example1/Nissan/Nissan6.eng` | `torque` 2000-5000 rpm | 6.5, 6.6 |
| `Nissan_390` | 390 mm inlet | `.../Nissan5.eng` | `torque`; `pulse5000` | 6.5, 6.8 |
| `Nissan_490` | 490 mm inlet | `.../Nissan4.eng` | `torque` | 6.5 |
| `Nissan_290_Adv12` | 290 mm, cam advanced 12° | `.../Nissan7.eng` | `torque`; `timing2000` spark 10-30° | 6.6, 6.7 |
| `VW8V_A4LowCost` | VW 1.6 L eight-valve | `legacy/CAEEng/A4LowCost.eng`, unchanged (V1) | `torque` 1500-6000; `camA`, `camB` | 6.10, 6.11 |
| `A2China_Baseline` | VW 1.6 L five-valve baseline | `data/baseline/A2China.eng` | `torque` 1500-6250 | 6.12 |
| `ChinaBora_CR93` | five-valve, CR 9.3 | `legacy/ESA/Data/Example2/ChinaBora92.eng`, CR changed | `timing4000` spark 8-24° | 6.13 |
| `ChinaBora_CR103` | five-valve, CR 10.3 | the same, CR changed | `timing4000` | 6.13 |
| `ChinaBora98_Dia355` | 35.5 mm runners | `.../ChinaBora98.eng`, inlet `.maf` and lambda 0.91 changed; each row at the test's spark | `torque` 1500-6500 | 6.14 |
| `ChinaBora98_Dia41` | 41 mm runners | the same, at its own test's spark | `torque` | 6.14 |
| `ChinaBora98_Final` | final prototype | `.../ChinaBora98.eng` | `torque` | 6.15 |

Every grid row runs 8 cycles. Spark advance comes from the engine's `.spk` map unless the
grid sets it (column 13, timing loops); cam timing and lift come from the `.eng` unless
the grid sets them (columns 7 to 12, Figure 6.11).

**Manifold variants are separate cases, not grid rows.** A grid row's file overrides
(columns 3 to 6, `IManfFile` to `ECamFile`) do reach the run - since `ISSUES.md` A30 the
row's engine is rebuilt on the files its grid names, as the original's `InitVars` reloaded
them (`ICEngine2Z.pas:994-1009`) - but the suite keeps one manifold per `.eng` by choice,
so that every input of a case sits in its own folder.

## What does not run

**`VW8V_A4LowCost` runs**, in Corrected, at every speed of Figures 6.10 and 6.11. Five
causes were found and fixed, by moving the case's inputs onto the working
`A2China_Baseline` one group at a time and by tracing the stops:

- **λ below about 0.97** - **fixed** (`ISSUES.md` A34). The burnt-gas equilibrium matrix
  was too ill-conditioned for double; it is now retried in double-double, and the case
  runs at its own `Lambda=0.92`.
- **The 1999 exhaust area profile** - **fixed behind the switch** (`ISSUES.md` A36, B83).
  `A4LowCostEx.maf` steps its area from 611 to 1452 mm² a millimetre at a time, and the
  original's plus-and-minus-two-millimetre area gradient reads each step as a pressure
  source several times the pressure, driving an interior point of the exhaust pipe
  negative in blowdown. Under Corrected, or `B83=1`, each step is a junction conserving
  mass and energy. `A2China_Baseline` on this exhaust runs at every speed tried, within a
  few per cent of its own torque. Legacy still stops, on the exhaust valve's reverse-flow
  solves that the other corrections repair.
- **The inlet valve at opening** - **fixed behind the switch** (`ISSUES.md` B84). This
  engine's `IVF` and `IVFR` are zero, and the open routine's first pass then measured the
  pipe end against the previous valve event's throat, and drove gas into a cylinder 34 kPa
  above the pipe at 1500, 2000 and 3000 rpm. Under Corrected, or `B84=1`, a valve that has
  just opened starts from a throat at rest at cylinder pressure.
- **Cam B's earlier inlet opening** - **fixed behind the switch** (`ISSUES.md` B85). At
  the last open step before the inlet closes the valve is half a micrometre open, and the
  throat velocity solve's root lies below its bracket's lower end of a millionth of the
  throat velocity. Under Corrected, or `B85=1`, the solves bracket from zero.
- **One-cycle results** - **fixed behind the switch** (`ISSUES.md` B86). Cam A at 4500 rpm
  and cam B at 5000 stopped after their single-zone first cycle, whose inlet and exhaust
  totals happened to agree within the convergence tolerance, and reported 194 and 180 Nm,
  -89 and +80 Nm in the figure's difference. Under Corrected, or `B86=1`, a run reports
  no earlier than its first two-zone cycle.

The cams are not swapped. The original counted torque from the work between inlet closing and exhaust opening only, so cam B's earlier exhaust opening moved work the gas still does out of torque, and cam B minus cam A was negative at every speed (12.3 Nm rms). Under B87 torque is the cycle's net work less friction, and the delta is 5.3 Nm rms, positive at speed as measured though smaller (`ISSUES.md` B87, F7). The case is 13.5 % rms against the measured Figure 6.10, 13.1 % below it, since B90's flame-development delay; the case is short of air (`ISSUES.md` F8), which the over-efficiency of the earlier corrections had hidden (7.1 %, 4.6 % above, under B89; 10.2 % rms, 9.3 % below, with the Barnes-Moss curve), which it is compared with as shape
(V3). Nothing in the suite substitutes inputs to make it run, because that would be
fitting.

## Measured channels beyond torque

Torque is the product of how much air the engine draws and how much brake work it gets from
each kilogram, so a torque error can hide two that cancel. The test figures, whose ids start
with `T`, compare those two separately wherever a test sheet records fuel flow and lambda
(`CORRELATION.md`, step 1):

| Figure | Case | Test sheets | 2002 model |
|---|---|---|---|
| T1 | `ChinaBora98_Dia355`, the 35.5 mm runners of Figure 6.14 | `35_5 Test Data` | `Model_770_355` |
| T2 | `VW8V_A4LowCost`, cams A and B of Figure 6.11 | `101M`, `101L` | `026109101M`, `026109101L` |

- **Air flow**, kg/h: measured as fuel flow x lambda x 14.605, Heywood's gasoline's stoichiometric
  ratio (M1); ESA.NET's as its fuel flow x its lambda x the ratio its run burns at, the formula's
  in Corrected (B96) and the `.eng`'s `AFRatio` in Legacy; the 2002 model's as its mixture inducted
  (`MIn`) less its fuel.
- **Brake work per kilogram of air**, kJ/kg: brake power over air flow. Unlike SFC it barely
  depends on lambda (within 1 % from lambda 1 to 0.92, `ISSUES.md` F8), so it is the efficiency
  channel even where a case and its test ran different mixtures.

Both are compared in per cent, at every speed, like torque. `data/thesis/README.md` describes
the files.

## Assumptions

The thesis text leaves some inputs open. Each case uses the reading the evidence supports
best (the source spreadsheets in `data/thesis/source/`, the legacy file names and dates,
the thesis text, in that order), and nothing is adjusted to bring a result nearer the
measured curve. Each figure in `suite.json` lists the entries it depends on.

| Id | Assumption | Evidence |
|---|---|---|
| N1 | The Nissan cases are `Example1/Nissan/Nissan4.eng` to `Nissan7.eng`, unchanged | They carry Table 6.2 exactly (bore 89, stroke 96, CR 8.3, valves 38/34 mm, 20/40/60/30°). Their `.spk` maps equal the spark advance at every point of `ModellingPerformance_Final.xls`. The spreadsheet's tests ran with cylinder 1's inlet open to atmosphere and the custom exhaust, which are tests 4 to 7 of Table 6.1; the model has no cylinder interaction either way |
| N2 | The legend's 210/310/410 mm are tract lengths; the cases' `NissanInlet_290/390/490.maf` are total flow lengths including the 80 mm port | Section 6.4.2 and Table 6.1 |
| N3 | The 2002 model ran at the engine file's own settings, including `Lambda=1.05` | The spreadsheet's Lambda column reads 1.05 throughout |
| N4 | The timing loop is at 2000 rpm, 290 mm inlet, cam advanced 12° | The measured loop in `ModellingPerformance_Final.xls` (sheet TestPerf2: 2000 rpm, spark 15.5/19.7/24.0°) is Test 7 |
| N5 | Point A is on the runner at the cylinder head flange, 80 mm upstream of the valve: the case's 390 mm is the 310 mm tract plus the 80 mm port inside the head (N2), and the series' `station` is `80 mm` (the pressure interpolated there). Until 2026-12-08 it was the grid point at the valve, where the amplitude is 1.72 times the measured against 1.57 here (`CORRELATION.md` step 4). The thesis's 0-720° axis counts from firing top dead centre, so the report shifts ESA.NET's trace, which counts from intake top dead centre, by 360° | "As close as possible to the cylinder head", for a transducer on the fabricated tract (section 6.4.2). The thesis's measured and model traces have their ram peak just before 580°, which is inlet valve closing (40° ABDC) counted from firing TDC. ESA's recorder puts inlet valve closing at IVC + 360 = 220° (`ManifoldCaptureWindow`), and that is where its own peak falls. The recorder keeps only the original's capture window, so ESA.NET has no trace from 580° to 720° |
| V1 | The eight-valve engine is `legacy/CAEEng/A4LowCost.eng`, including its fixed 15° spark, λ 0.92, and constant 20 kPa, 400 °C back pressure. The file is in the older `[InManifold]` schema: plenum pressure in kPa, wall temperatures in Celsius, grid sizes as fixed counts under `[Calculation]` | It is the only eight-valve definition that survives, named after the project and dated within it. Its cam profile 050 109 113 B is the "050 B" of the Kick-Up spreadsheet. The loader translates the older schema's units as the predecessor's own `Edit.pas` and `GridSizes.pas` (CAEEng backup) did (`ISSUES.md` A31-A33), so the case is a byte copy |
| V2 | The long production manifold `06A133205G long.maf` (658 mm) stands in for both the final prototype manifold of Figure 6.10 and the 630 mm aluminium manifold of the cam study | Neither manifold file survives |
| V3 | Figure 6.10 is compared as shape, not level | The case is the pre-development engine; the measured curve is the final one |
| V4 | Cam A and cam B are Table 6.3's timings and lifts on the `050109113B` profile shape, the same lift for both valves | The cams' own profiles (026 109 113B and 113D) are not in the backup. `China Cam Effect Modelling.xls` identifies cam A as 026 109 101M and cam B as 101L. Its cam data block, profile 113B, is cam A's 8.6 mm and 23/66/51/38 exactly, and its `Torque(101L-101M)` table is the figure's model and test series to the digit. Cam B's own block is not in the workbook. The thesis model ran `VWCh101M.eng` and `VWCh101L.eng` on `VWChina630T.maf` with 1050 mm of exhaust to the first box, at 10° spark; none survives, and the case's 15° makes no difference to the difference (`ISSUES.md` F7) |
| C1 | Figure 6.12 is `data/baseline/A2China.eng`, the reference run's engine | `China_5V Baseline Modelling.xls` names the same engine, manifold and spark map; `ThesisCorrelationTests` uses it |
| C2 | The compression ratio cases are `ChinaBora92.eng` with only `CR` changed, to the legend's 9.3 and 10.3 | `ChinaBora92/98/103.eng` are the compression ratio series; 92 says 9.2 where the figure says 9.3. `ChinaBora103.eng` was not used: it names a `ChinaBora103.spk` that does not exist and a different manifold, so it would change two things at once |
| C3 | The timing loops are at 4000 rpm | Not recorded anywhere that survives. The measured torque (143-153 Nm) is the engine's level at its 4000 rpm peak |
| C4 | Figure 6.14 is `ChinaBora98.eng` (CR 9.72) with `A3TumbleInlet_M770_355.maf` and `A3TumbleInlet_M770_41.maf`, run at the tests' own spark and lambda | `China_5V Model vs Test Diameters.xls` names exactly these, and the engine tested measured CR 9.715. The thesis text's 686 mm and 10.3:1 describe the project, not this run. Its `35_5 Test Data` and `41 Test Data` sheets record each test's lambda (0.89 to 0.93) and spark advance per speed, and the first fuel flow and SFC too. `ChinaBora98.eng` runs lambda 1 and `ChinaBora98.spk`, which are neither test's, so each grid row carries its test's spark (the sheet's `MBT` column; the sheets do not say which advance was run, and it is at or below the `KLSA` column where both are given) and the derived `.eng` the sheets' mean lambda, 0.91, a grid having no lambda column. Measured with the rest of the suite unchanged: 35.5 mm 19.2 to 19.3 per cent rms (bias +13.0 to +11.7), 41 mm 17.8 to 17.0 (+11.2 to +7.8). The inputs are the tests', not a fit (`ISSUES.md` F8) |
| C5 | Figure 6.15 is `ChinaBora98.eng` with its own `A3TumbleInlet_M770_36.maf` | `China_5V Final Model vs Test.xls`, whose first model sheet is `Model_770_36`, could not be saved (`data/thesis/README.md`). `ChinaBora103N.eng` (CR 10.3, the same manifold) is the alternative |
| C6 | The five-valve dynamometer curves are torque corrected to Directive 80/1269/EEC's reference atmosphere, 298 K and 99 kPa dry, and the cases' `FPlenumP=(99000)` at `TAtm=25` is that atmosphere | The sheets' `CorrFact` is the directive's `(99/Ps)^1.2 (T/298)^0.6` (Annex I, 6.4.1) to 1e-5 on every row, and Figure 6.14 plots the corrected column to 0.01 Nm. `PAtm=101.325` against the standard's 100 kPa total moves torque 0.1 to 0.6 % and is left (`CORRELATION.md` step 5) |
| M1 | The test fuel's stoichiometric air-fuel ratio is that of the fuel Corrected burns, Heywood's gasoline C8.26H15.5, 14.605 against the model's air, so measured air is fuel flow x lambda x 14.605 | The sheets record fuel flow and lambda but no air flow, and lambda is relative to the real fuel's own ratio. The test fuel was 95 RON gasoline (`35_5 Test Data`); Heywood's two analysed gasolines are 14.37 and 14.64 (Table 4.11). Until B96 this was the 14.5 every case's `.eng` declares; changed with the user's approval, it raises the measured air 0.7 per cent (`ISSUES.md` B96) |
