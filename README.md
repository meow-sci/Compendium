# Compendium
KSA Game mod - Creates a window with information and minor utilities for loaded celestials

Without ModMenu, click **Compendium** in the game's menu bar to open the window.
When ModMenu is loaded, use its existing **Compendium Window** entry instead;
the standalone menu item is hidden to avoid duplicate entries.

The vessel encounter/aerobraking pane refreshes its selected vehicle from the live
game and clears cached estimates and drag tables when switching vessels, loading
a save, changing systems, or rewinding game time. A selection with the same vessel
ID is rebound to its loaded instance; a missing vessel shows as unavailable.

## Aerobrake refresh and comparison log

The modeling toggle selects **Trial run (slider)** (default) or
**Realtime (orbit periapsis)**. Trial run uses the slider's hypothetical periapsis.
Realtime disables the slider and uses each encounter's live orbit/flight-plan
periapsis, retaining its full precision and allowing impact trajectories or
periapses above the atmosphere. Future encounters use their own planned periapsis,
not the current parent body's periapsis. Switching back restores the slider value
(subject to its normal atmosphere bounds). Estimates and chart markers use the
same selected source.

**Show Selected Axis** draws the chosen velocity-forward body axis as a colored
arrow from the selected vehicle's center. Clearing the axis selection hides the
arrow, and loading a save turns the display off.

Both modes simulate a **full pass from atmospheric entry**, including the selected
RCS assumption. Realtime does not mean a simulation of only the remaining portion
of a pass already in progress, and future encounters may still be approximate.

The **Estimate RCS use** button toggles propellant/mass loss during the simulated
atmospheric pass (off by default), using the former **Moderate** rate,
with **no net thrust** or added lateral force. As mass falls, the same aerodynamic
force causes greater acceleration. Off preserves the original constant-mass model.

When enabled, it consumes `0.00000475` times the initial vehicle mass per second, based on
the actual tank losses in the original two logged Titan passes. For a 205-tonne
vehicle this is approximately **0.97 kg/s**. This is an exploratory assumption,
not a vehicle-specific RCS performance prediction. The rate is fixed from the initial
mass and consumption stops when the vehicle's total current propellant is
exhausted; dry mass is preserved. Individual RCS feed tanks are not reconstructed.
When the simulated consumption reaches the vehicle's current propellant, the per-axis
RCS line shows a red `(warning - rcs fuel may run out)` note.
The **Predict aero effects** fudge was tried and removed: it was not promising, at least yet. Its empirical
periapsis correction did not track the observed deviation across Earth, Mars, and Titan.
Each axis shows its simulated peak q against the game's 200 kPa maximum aerodynamic load
(`VehicleStructuralLimits.MaxDynamicPressure`) and turns red when the prediction exceeds it.
The pane shows the assumed rate and each completed prediction's
consumption/final mass. Toggling the option recomputes estimates, but does not
change the game or an already frozen in-progress prediction.

In the vessel pane, **Force refresh aerobrake inputs** clears Compendium's encounter,
drag-table, and simulation caches, rereads the live vehicle/flight-plan/celestial
data, and rebuilds estimates using the current controls. It does not change the
game's physics, orbit, or atmosphere. A completed pass or an already frozen
in-progress prediction is not erased by this button.

**Save last completed aerobrake to CSV**, directly below it, appends one row per
click to `Logs\aerobrake-encounters-v7.csv` inside the installed Compendium mod folder.
The file is flushed on each save and retained across game launches and save loads;
existing rows are never overwritten. The button does nothing until a full pass
with a pre-entry estimate has been observed. Repeated clicks append the same last
completed pass again, with a new logging timestamp and `record_id`.
Lift diagnostics use a new schema/file; existing original through v5
encounter logs remain untouched. The same button also appends available time-series
diagnostics to `Logs\aerobrake-lift-samples-v1.csv`, linked by that `record_id`.
Both headers are checked before appending. A write failure is reported explicitly;
the two files are not transactional, so either may contain a partial write.

View the vessel's estimates before entry: the latest displayed prediction for
that body (including the height-source mode, chosen periapsis, accuracy, RCS option,
and selected axes) is frozen
when the selected vehicle crosses into the atmosphere. Tracking continues with
the window or game HUD closed. Only a subsequent outbound atmosphere exit completes
a pass; launching from inside the atmosphere, an impact/landing, or an entire pass
skipped between samples does not produce a completed record. Switching selected
vessels discards unfinished tracking; each vehicle's last completed pass remains
available in the current timeline. Loading a save, replacing systems, or rewinding
time clears in-memory histories, not rows already written to disk.

Each CSV row contains the prediction inputs and results for all three axes
(unused axes are marked off), last observed outside-atmosphere inbound state,
first observed outside-atmosphere outbound state, energy and speed loss,
post-pass orbit, sampled closest approach, peak pressure/acceleration/thrust,
and maximum sample interval. Column names specify SI units; energies are specific
orbital energies in J/kg relative to the encounter body, not total vehicle energy.
Errors are **predicted minus actual**. For speed comparisons the actual energy
is converted to an equivalent speed at the atmosphere-top radius, to avoid comparing
speeds sampled at different altitudes. Entry/exit times are interpolated between
samples; extrema are sampled, not guaranteed true peaks.

The prediction is still hypothetical if the chosen periapsis differs from the
flown orbit. Actual energy change includes thrust and any other forces, not just
drag, and measured acceleration includes other non-gravitational loads. Inspect
the thrust, mass/propellant, part-count, sample-gap, and periapsis columns before
attributing a discrepancy to the estimator. Incomplete/impacting predictions have
blank loss/final-orbit columns rather than misleading zero-loss values.

### Interpreting diagnostic columns

Schema v7 retains the frozen `prediction_height_source` (`trial_slider` or
`realtime_orbit`) and retains each axis's RCS setting, mass-flow rate, propellant
budget, predicted consumption, final mass, and the v2 diagnostics.
For log compatibility, `rcs_use` remains `Moderate` when enabled and `None` when off;
older CSV files keep their original schema. The log file is now `aerobrake-encounters-v7.csv`.
Observed-path drag comparisons apply the same frozen RCS mass-loss assumption.
The diagnostic columns include:

- Endpoint pulse-gated and step-duty-weighted nozzle thrust, with
  separate average RCS (`ThrusterController`) and main-engine (`EngineController`)
  vectors, signed orbital work, and sampled propellant use. Unclassified
  controllers have separate work/consumption columns. RCS attitude corrections
  can consume propellant even when opposing thrusters produce no net translation.
- Airflow direction in vehicle-body coordinates, body rates, solver versus profile
  density, and residual opposing/radial/lateral acceleration at pre-entry,
  post-exit, sampled closest approach, and sampled peak pressure.
- For each selected axis, pressure-weighted airflow misalignment, the frozen
  estimator's CdA/drag acceleration at closest approach and peak pressure, and
  its drag work integrated along the **observed** path. This helps distinguish a
  force-model error from a prediction that flies too low or stays in air too long.
- Diagnostic coverage, simulation/measurement intervals, and the difference
  between orbital energy change and sampled nongravitational work.

Positive thrust work adds orbital energy; negative work removes it.
`actual_loss_plus_sampled_thrust_work_j_kg` adds this signed work to the net
orbital loss, giving an approximate non-thrust loss, **not an exact drag-only
measurement**. Residual acceleration subtracts endpoint pulse-gated nozzle thrust and
can still include lift, buoyancy, and other forces. Snapshot acceleration and
frame-averaged nozzle statistics do not necessarily describe identical intervals.
Work/consumption integration is sampled, uses endpoint nozzle performance, and
does not reconstruct attitude changes or pulse timing within a frame. The game's
`ThrustFraction` represents chamber pressure relative to design pressure, already
reflected in nozzle performance; it is not multiplied into force again.
`DutyCycle` supplies the sampled time-on weighting instead. Check sample gaps, coverage,
and energy closure before drawing conclusions. On-rails and wrong-body environment
samples are excluded from integration; missing diagnostics are blank, not zero.
The derived sampled nozzle/RCS consumption can substantially overcount brief
pulses because it does not reproduce the solver's substep pulse clipping. Use
pre/post tank differences for measured consumption; the RCS rate is calibrated
from those differences, not from the derived consumption or work columns.

Nominal (ungated current-performance, not full-throttle) nozzle thrust is explicitly
labeled as such in v2. The original log's
`actual_sampled_peak_thrust_n` came from the game's `ComputeLiveThrust()`, which
does **not** apply firing fractions; it does not demonstrate a main-engine burn.
Likewise, the pre/post total propellant difference includes RCS use and does not
identify which propulsion system consumed it. Diagnostic collection does not alter
the estimate; the optional RCS toggle is a separate, explicit mass-loss assumption.

### Lift-direction investigation

These are **observations only**: no lift force is modelled.
Side acceleration is measured nongravitational acceleration with
its air-relative parallel component removed. Its outward axis is the body's radial
direction projected perpendicular to airflow, so descending drag's ordinary outward
radial component is **not** counted as lift. Positive outward values point away
from the celestial. Orbit-normal values follow `position cross inertial velocity`.
Raw values and approximate **average-thrust-subtracted** values are logged separately;
unlike the older residual columns, these subtract duty-weighted average thrust.
Neither is an isolated aerodynamic-force measurement.

Local two-body osculating-periapsis rates quantify total and side-acceleration
effects. Positive rates raise periapsis. Integrals are recorded for the whole
sampled pass and separately **up to sampled closest approach**, since outbound
forces can cancel an inbound periapsis increase. The total-rate closure compares
its integral with the observed pre/post periapsis change. Inspect coverage and
sample gaps before interpreting these approximations; near-circular periapsis
derivatives and degenerate geometry are left blank. The `no_sampled_thrust` subset
requires zero sampled fuel flow and negligible endpoint/average net thrust; it
does not prove that no brief RCS pulses occurred between observations.

The companion CSV retains body-frame vectors, timing, orbital state, directional
projections and periapsis rates at least five simulated seconds apart, plus the
final sample. Storage is bounded to 4096 regular samples plus the final endpoint;
`lift_trace_capped` reports truncation. Integrals continue using **every observed
frame**, even after the time-series cap. Missing, on-rails or wrong-body diagnostic
intervals reduce coverage instead of being treated as zero force.

## Building and game source

The project targets .NET 10 and uses game assemblies from
`C:\Program Files\Ahwoo\Games\Kitten Space Agency`. Build with
`dotnet build src\Compendium.csproj`; the build also deploys the mod to
`%USERPROFILE%\Documents\My Games\Kitten Space Agency\mods\Compendium`.
For a different install location, pass `-p:KSAFolder="C:\path\to\game"`.

Run the game-free aerobrake regression checks from the repository root with
`dotnet run --project tests\Compendium.Tests -p:SendBuildToTestDir="$PWD\src\bin\aerobrake-tests"`.
This builds the mod without deploying to the installed copy. For a different
game location, also pass `-p:KSAFolder="C:\path\to\game"` before `--` and
`"C:\path\to\game"` after `--`. The checks use the installed managed game assemblies
but do not start the game or change saves; their CSV files are temporary.

After updating the game, run `pwsh .\tools\Refresh-Decompiled.ps1` to regenerate
the local, gitignored source reference with ILSpy (`ilspycmd`). Use `-GameDir`
to override the install location and `-Assemblies` to select assemblies.
The script replaces each selected assembly's old source and writes
`decompiled\VERSION.txt` only after all selected assemblies decompile successfully.
Current game libraries use `Brutal.Numerics.dll`, `Brutal.Core.dll`, and
`Brutal.Strings.dll` instead of the former `Brutal.Core.*` assembly names.

## Target selection

The Stars category offers target selection for orbiting stars, using the currently
controlled vehicle. Select the target again, or click the Current Target indicator,
to clear it. Target selection is disabled when no vehicle is controlled.

Fixed stars and root barycenters can also be selected as **navigation-only targets**.
Harmony patches provide their navball target marker, native TGT reference frame,
rotation hold, and Toward/Away attitude
tracking without inventing an orbit or changing the game's celestial definitions.
After selecting a root target, use the native TGT panel's Toward/Away or rotation
hold buttons (requires a controllable vehicle). **Track Toward** and **Track Away**
in Compendium remain available too. The TGT navball mode and relative distance/speed
readouts also work. Root closest distance and time are estimated over the next
10 game years of available coast flight-plan patches, excluding planned burns.
The estimate samples the trajectory and refines sampled local minima; short
encounters can be missed. Distances are center-to-center, not surface altitude.
The minimum can be at the current time or the end of the search window, so it is
not necessarily a future flyby. The search refreshes at most once per real second
on an unchanged plan (sooner when simulation time advances by 60 seconds or the
cached approach passes); no available patches leaves the readouts disabled.
The root's fixed orientation defines its TGT frame, so rotation hold is inertial
relative to that root, not continuous pointing toward it (use Toward for that).
These targets are per vehicle, session-only, and are not saved with the game.
Selecting a native target replaces the navigation-only target; clearing it or
unloading Compendium ends root-target tracking. Rendezvous planning, docking/Align,
and the native Target Track window still require a native orbiting target.
