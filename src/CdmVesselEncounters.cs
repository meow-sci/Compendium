// Aerobrake encounter estimates
//
// Encounters: CollectCelestialEncounters reads the vehicle's flight plan and records each predicted closest approach
// (periapsis) per celestial. Its closest distance, speed and energy describe the current orbit (the real plan, or an estimate
// when the plan has no encounter for that body).
//
// Periapsis source: in realtime mode the estimate uses the live orbit's periapsis. In slider mode it uses the selected height.
// Only the current parent body is estimated in slider mode. Pre-encounter values are per-body snapshots.
//
// Slider mode (immediate burn): ComputeImmediateBurn finds a cheap, crude course change from the vehicle's current position
//   onto an orbit whose periapsis equals the selected height. Only the post-burn eccentricity is searched, on a log grid with a
//   local refinement. Delta-v is the radial plus tangential change at the burn point. The post-burn angular momentum and energy
//   feed the drag pass. The burn must start at or above the atmosphere top and the target periapsis must lie inside the current orbit.
//   Below the atmosphere top, no immediate burn can reach the target, so the warning is shown and realtime is forced.
//
// Pass simulation: SimulateAerobrakePass integrates gravity and drag (RK4) from the atmosphere top, along the entry orbit, to
//   exit. Factors considered:
//   - Atmosphere density (PhysicalAtmosphere.ComputeDensityAtAltitude), clamped to the atmosphere height.
//   - Relative air speed with co-rotation: the atmosphere spins with the body (v_rel = v - spin × r).
//   - Drag area CdA over mass, from the game's per-face AeroSurface drag tables when a mesh exists. Otherwise, the
//     directional CdA plus a 0.1 × surface-area skin term.
//   - Physics-step drag saturation, 1 / (1 + drag × dt), which matches the game's integrator.
//   - Optional RCS propellant use, which lowers mass during the pass (aerobrakeEstimateRcsUse).
//   - With RCS use, a lift term from the held attitude: the air hits the body at the angle between inertial velocity and
//     air-relative velocity, giving lift = q × projected area × CL_α × sin α, perpendicular to the air-relative velocity.
//   - Lowest point, peak dynamic pressure (q), peak deceleration, speed and energy lost, aerodynamic delta-v (the vector
//     integral of drag and lift, excluding gravity), and the exit orbit's periapsis and apoapsis.
//   The results report whether the pass completes, impacts, or never reaches the atmosphere.
//
// Output: DrawRefinedAerobrakeEstimate shows the per-axis pass results for the selected drag directions. The Less/More
//   accuracy toggle only changes the grid. The surface drag tables and the atmosphere chart are cached per configuration.
//
// Freeze: a pass's values are frozen from its start until it ends.
//   - Above the barometric cutoff, UpdateFrozenEncounter saves a per-body pre-pass snapshot.
//   - Below the cutoff, the snapshot is held, unless the freeze toggle is off, in which case values track live.
//   - The freeze releases when the vehicle leaves the atmosphere outbound, changes parent, or lands.
//   - If slider mode becomes infeasible during the pass, realtime is forced for that encounter, with the freeze
//     built from the snapshot.
//
// Realtime mode: uses the live orbit as-is. It is not changed by the slider logic.

using BepuUtilities.Memory;
using Brutal.ImGuiApi;
using Brutal.Numerics;
using KSA;
using KSA.Aero;
using ImGui = Brutal.ImGuiApi.ImGui;

namespace Compendium
{
    public partial class Compendium
    {
        // One predicted closest approach to a celestial on the selected vessel's flight plan.
        // Distances are meters, speeds m/s, energy J/kg; all relative to the celestial.
        private readonly record struct CelestialEncounter(
            Celestial Celestial,
            string CelestialId,
            UniverseTime ClosestApproachTime,
            double ClosestDistance,
            double ClosestAltitude,
            double SpeedAtClosestApproach,
            double SpecificOrbitalEnergy,
            // Rate (rad/s) of the celestial's spin about the encounter orbit normal; the atmosphere co-rotates with it.
            double AtmosphereSpinRate,
            bool IsCurrentBody,
            bool IsEstimate);

        private static bool showNotes = false;
        private static readonly List<CelestialEncounter> selectedVesselEncounters = new List<CelestialEncounter>();
        private static CelestialSystem? vesselEncounterSystem;
        private static UniverseTime? vesselEncounterTime;

        // The vehicle's current state about its parent body (flight plan patch 0). Parent is null when there is none.
        private readonly record struct ImmediateBurnState(Celestial? Parent, double Radius, double RadialSpeed, double AngularMomentum, double SpecificOrbitalEnergy, UniverseTime Time);

        private static ImmediateBurnState immediateBurnState;
        // Live orbit state of the vehicle, kept apart from immediateBurnState, which shows the frozen snapshot during a pass.
        private static ImmediateBurnState liveBurnState;
        // When off, estimates update every frame even during a pass.
        private static bool aerobrakeFreezeDuringEncounter = true;

        // Estimate held from the start of a pass until it ends, in either mode. Plan is null in realtime mode. Refined is filled on the first draw of the pass.
        private readonly record struct FrozenEncounterEstimate(CelestialEncounter Encounter, ImmediateBurnState Burn, CourseChangePlan? Plan, double PeriapsisAltitude, RefinedAerobrakeEstimate? Refined);

        private static FrozenEncounterEstimate? frozenEncounterEstimate;

        // Set when slider mode cannot reach the selected periapsis during an in-atmosphere pass. Realtime is forced for that encounter.
        private static CelestialEncounter? forcedRealtimeEncounter;
        // Set when the user manually returns to slider mode for a forced encounter, so it is not forced again.
        private static CelestialEncounter? sliderOverrideEncounter;

        private static bool IsSameEncounter(CelestialEncounter? known, CelestialEncounter encounter) =>
            known is { } k && ReferenceEquals(k.Celestial, encounter.Celestial) && k.ClosestApproachTime.Equals(encounter.ClosestApproachTime);

        private static bool IsListedEncounter(CelestialEncounter? known)
        {
            foreach (CelestialEncounter encounter in selectedVesselEncounters)
            {
                if (IsSameEncounter(known, encounter)) return true;
            }
            return false;
        }

        private static ImmediateBurnState ComputeImmediateBurnState(Orbit orbit, UniverseTime now)
        {
            if (orbit.Parent is not Celestial parent) return default;
            StateVectors state = orbit.GetStateVectorsAt(now);
            double radius = state.PositionCci.Length();
            if (!(radius > 0)) return default;
            double speed = state.VelocityCci.Length();
            double mu = ((IParentBody)parent).Mu;
            return new ImmediateBurnState(parent, radius, double3.Dot(state.PositionCci, state.VelocityCci) / radius,
                double3.Cross(state.PositionCci, state.VelocityCci).Length(), 0.5 * speed * speed - mu / radius, now);
        }

        // Burns from the Plan button are placed this many seconds after the press. The course is recomputed from the orbit state at that time.
        private const double PlanLeadSeconds = 60.0;

        // Last Plan button result shown under the course line. Empty when there is nothing to report.
        private static string planStatus = string.Empty;
        private static Burn? plannedCourseChangeBurn;
        private static Celestial? planStatusBody;

        // Recomputes the course change for the lead time and adds it as a flight computer burn. Returns false with the reason in status when it cannot be added.
        private static bool TryPlanCourseChangeBurn(Vehicle vehicle, CelestialEncounter encounter, PhysicalAtmosphere atmosphere, double periapsisAltitude, out Burn? burn, out string status)
        {
            burn = null;
            UniverseTime planTime = Universe.GetElapsedTime() + PlanLeadSeconds;
            PatchedConic? patch = vehicle.FlightPlan.TryFindPatch(planTime);
            if (patch == null)
            {
                status = "No flight plan patch at burn time.";
                return false;
            }
            CourseChangePlan plan = ComputeImmediateBurn(atmosphere, encounter, periapsisAltitude, ComputeImmediateBurnState(patch.Orbit, planTime));
            if (!plan.Feasible)
            {
                status = "Course change is not feasible at burn time.";
                return false;
            }
            if (!FlightComputerBurnPlanner.TryAddBurn(vehicle, planTime, plan.DeltaVVlf, out burn, out status)) return false;
            status = $"burn added at +{PlanLeadSeconds:N0} s ({plan.DeltaV:N1} m/s).";
            return true;
        }

        internal static void ResetVesselEncounterState()
        {
            planStatus = string.Empty;
            plannedCourseChangeBurn = null;
            planStatusBody = null;
            ResetAerobrakeTracking(clearCompleted: true);
            selectedVesselObject = null;
            vesselEncounterSystem = null;
            vesselEncounterTime = null;
            frozenEncounterEstimate = null;
            forcedRealtimeEncounter = null;
            sliderOverrideEncounter = null;
            AerobrakeAxisRenderer.ShowSelectedAxis = false;
            ClearVesselEncounterCaches();
        }

        private static void ClearVesselEncounterCaches()
        {
            selectedVesselEncounters.Clear();
            refinedAerobrakeEstimates.Clear();
            lastPreEncounterEstimates.Clear();
            lastPrePassStates.Clear();
            surfaceDragTables.Clear();
            surfaceDragTableSource = null;
        }

        private static void RefreshSelectedVesselState()
        {
            CelestialSystem? system = Universe.CurrentSystem;
            Vehicle? vessel = selectedVessel == null ? null : system?.Get(selectedVessel) as Vehicle;
            UniverseTime now = Universe.GetElapsedTime();
            bool newTimeline = !ReferenceEquals(system, vesselEncounterSystem)
                || (vesselEncounterTime.HasValue && now < vesselEncounterTime.Value);
            // Save loads can replace vehicles without changing their IDs or the current system.
            if (newTimeline || !ReferenceEquals(vessel, selectedVesselObject))
            {
                ResetAerobrakeTracking(clearCompleted: newTimeline);
                frozenEncounterEstimate = null;
                forcedRealtimeEncounter = null;
                sliderOverrideEncounter = null;
                ClearVesselEncounterCaches();
            }
            selectedVesselObject = vessel;
            vesselEncounterSystem = system;
            vesselEncounterTime = now;
        }

        private const float AerobrakeHeightSliderMinKm = 0.1f;
        // Used only when no found encounter has an atmosphere.
        private const float AerobrakeHeightSliderFallbackMaxKm = 500f;
        private static float aerobrakePeriapsisHeightKm = 50f;
        private static bool aerobrakeUseOrbitPeriapsis;

        // Both modes use the same drag model and co-rotation. The accuracy toggle only selects the grid sizes.
        // Without an aero mesh, the 0.1 × surface area skin term is added to the directional CdA.
        private static bool aerobrakeMoreAccurate = true;

        // Game physics step (s) used by its drag saturation.
        private const float AerobrakePhysicsStepSeconds = 0.02f;

        // Table and simulation resolution for one accuracy mode.
        private readonly record struct AerobrakeGrid(int AltitudeCount, int SpeedCount, double StepFractionOfHeight);

        // Simulation step is a fraction of atmosphere height (per entry-speed transit).
        private static readonly AerobrakeGrid AerobrakeLessAccurateGrid = new AerobrakeGrid(48, 40, 0.01);
        private static readonly AerobrakeGrid AerobrakeMoreAccurateGrid = new AerobrakeGrid(96, 80, 0.005);

        private static AerobrakeGrid GetAerobrakeGrid() => aerobrakeMoreAccurate ? AerobrakeMoreAccurateGrid : AerobrakeLessAccurateGrid;

        private static bool aerobrakeEstimateRcsUse;
        private static int aerobrakeRcsUseLevelIndex = 1;
        // Keys of "encounterIndex-axis" whose detail lines are expanded with the forward line's arrow button.
        private static readonly System.Collections.Generic.HashSet<string> aerobrakeAxisDetailsOpen = new();
        private static readonly string[] AerobrakeRcsUseLevelNames = { "Light", "Medium", "Heavy" };
        // Light and Heavy scale the Medium rate by guessed multipliers, not by measurement.
        private static readonly double[] AerobrakeRcsUseLevelScales = { 0.5, 1.0, 2.0 };

        // The limit the game uses for dynamic pressure (VehicleStructuralLimits.MaxDynamicPressure), in Pa.
        // The game will add more factors figuring out max dynamic pressure and max g loads in the future as the current methods like EffectiveMaxGLoad are not implemented yet.
        private const double AerobrakeMaxDynamicPressure = VehicleStructuralLimits.MaxDynamicPressure;

        // Mean measured tank loss per initial mass per second from the two Titan passes, not sampled nozzle flow. This is the Medium level.
        private const double AerobrakeMediumRcsMassFractionPerSecond = 4.75e-6;

        private static double GetAerobrakeRcsMassFractionPerSecond() => aerobrakeEstimateRcsUse
            ? AerobrakeMediumRcsMassFractionPerSecond * AerobrakeRcsUseLevelScales[aerobrakeRcsUseLevelIndex]
            : 0;

        // Lift slope (per radian of air angle) measured from the in-game lift samples above 200 km, with RCS holding the vehicle on OVEL.
        private const double AerobrakeRcsLiftCoefficientPerRad = 0.06;

        // Drag direction per body axis (X, Y, Z): 1 = +axis, -1 = -axis, 0 = not simulated.
        private static readonly int[] aerobrakeAxisDirections = { 1, 0, 0 };
        private static readonly string[] aerobrakeAxisNames = { "X", "Y", "Z" };

        internal static void DrawSelectedAerobrakeAxis(Vehicle vehicle, IViewport viewport) =>
            AerobrakeAxisRenderer.Draw(vehicle, viewport, selectedVesselObject, aerobrakeAxisDirections);

        // Outcome of one simulated atmospheric pass. Speeds/energies are for the vehicle at the atmosphere-top radius.
        // PeriapsisAltitudeAfter is the periapsis of the orbit the vehicle leaves on, which drag has changed from the planned one.
        // ClosestAltitude, ClosestSpeed and ClosestDynamicPressure are the lowest point, its inertial speed and its q along the simulated drag path.
        private readonly record struct AerobrakePassResult(
            double PeakDynamicPressure,
            double PeakDeceleration,
            double SpeedLost,
            double EnergyLost,
            double Duration,
            double ApoapsisAltitude,
            bool Impacted,
            bool Completed,
            double PeriapsisAltitudeAfter = double.NaN,
            double ClosestAltitude = double.NaN,
            double ClosestSpeed = double.NaN,
            double ClosestDynamicPressure = double.NaN,
            double ExitSemiLatusRectum = double.NaN,
            double ExitEccentricity = double.NaN,
            double AerodynamicDeltaV = double.NaN);

        // CdA/m at the initial mass; optional RCS consumption reduces mass as the simulated pass advances.
        private readonly record struct AerobrakeAxisInput(bool Selected, double CdAOverMass, double Mass, AerobrakeSurfaceDragTable? SurfaceTable)
        {
            public bool EstimateRcsUse { get; init; }
            public double RcsPropellantMass { get; init; }
            // Mesh area projected onto the drag axis (m²); the RCS-held lift term is only applied when it is positive.
            public double ProjectedArea { get; init; }
            public double RcsMassFractionPerSecond { get; init; }
            public string RcsUseLevelName { get; init; } = "None";
            public double RcsMassFlowRate => EstimateRcsUse ? Mass * RcsMassFractionPerSecond : 0;
            public double RcsPropellantUsedAt(double elapsedSeconds) => !EstimateRcsUse ? 0
                : Math.Min(RcsPropellantMass, RcsMassFlowRate * Math.Max(0, elapsedSeconds));
            public double MassAt(double elapsedSeconds) => Mass - RcsPropellantUsedAt(elapsedSeconds);
            public bool RcsRunsOutBy(double elapsedSeconds) => EstimateRcsUse
                && RcsMassFlowRate * Math.Max(0, elapsedSeconds) >= RcsPropellantMass;

            public double CdAOverMassAt(double altitude, double speed, double elapsedSeconds = 0)
            {
                double initial = SurfaceTable == null ? CdAOverMass : SurfaceTable.CdAAt(altitude, speed) / Mass;
                return !EstimateRcsUse || RcsPropellantMass == 0 ? initial
                    : initial * (Mass / MassAt(elapsedSeconds));
            }
        }

        // Surface drag table: altitude is linear over [0, atmosphere height], air-relative speed is log over [min, max] (m/s).
        private const double AerobrakeTableMinSpeed = 20.0;
        private const double AerobrakeTableMaxSpeed = 30000.0;

        // Drag area CdA (m²) of the game's aero surface model for one body axis, sampled on the grid above and interpolated bilinearly.
        private sealed class AerobrakeSurfaceDragTable
        {
            private readonly double[,] cdA;
            private readonly double top;
            private readonly int altitudeCount;
            private readonly int speedCount;

            // This constructor initializes the surface drag table with the given CdA values and the top altitude for normalization.
            public AerobrakeSurfaceDragTable(double[,] cdA, double top)
            {
                this.cdA = cdA;
                this.top = top;
                altitudeCount = cdA.GetLength(0);
                speedCount = cdA.GetLength(1);
            }

            // This method returns the drag area CdA (m²) for a given altitude and air-relative speed by bilinearly interpolating the precomputed table.
            public double CdAAt(double altitude, double speed)
            {
                double a = Math.Clamp(altitude / top, 0.0, 1.0) * (altitudeCount - 1);
                double s = Math.Clamp(Math.Log(Math.Max(speed, AerobrakeTableMinSpeed) / AerobrakeTableMinSpeed) / Math.Log(AerobrakeTableMaxSpeed / AerobrakeTableMinSpeed), 0.0, 1.0)
                    * (speedCount - 1);
                int a0 = Math.Min((int)a, altitudeCount - 2);
                int s0 = Math.Min((int)s, speedCount - 2);
                double fa = a - a0;
                double fs = s - s0;
                double low = cdA[a0, s0] * (1 - fs) + cdA[a0, s0 + 1] * fs;
                double high = cdA[a0 + 1, s0] * (1 - fs) + cdA[a0 + 1, s0 + 1] * fs;
                return low * (1 - fa) + high * fa;
            }
        }

        // Atmosphere identity prevents reuse across systems with the same celestial IDs.
        private static AeroSurface? surfaceDragTableSource;
        private static readonly Dictionary<(PhysicalAtmosphere Atmosphere, int Axis, int Direction, AerobrakeGrid Grid), AerobrakeSurfaceDragTable> surfaceDragTables = new();

        // One axis (X, Y or Z forward) of a refined estimate. PeriapsisAltitude is the selected height; it is NaN when the axis is not selected.
        private readonly record struct RefinedAerobrakeAxis(string Label, bool Selected, double PeriapsisAltitude, AerobrakePassResult Pass);

        private readonly record struct RefinedAerobrakeEstimate(
            Celestial Celestial,
            PhysicalAtmosphere Atmosphere,
            double Mu,
            double Radius,
            UniverseTime ClosestApproachTime,
            double PeriapsisAltitude,
            double SpecificOrbitalEnergy,
            double SpecificAngularMomentum,
            double AtmosphereSpinRate,
            double PhysicsStepSeconds,
            AerobrakeGrid Grid,
            int[] AxisDirections,
            AerobrakeAxisInput[] Inputs,
            RefinedAerobrakeAxis[] Axes)
        {
            public bool UsesOrbitPeriapsis { get; init; }
            // Angular momentum of the live orbit; the drawn current orbit uses it in both modes.
            public double CurrentAngularMomentum { get; init; }
            // Slider-mode course change; null in realtime mode.
            public CourseChangePlan? CourseChange { get; init; }
        }

        private static double GetAerobrakePeriapsisAltitude(CelestialEncounter encounter)
        {
            if (TryGetFrozenEstimate(encounter, out FrozenEncounterEstimate frozen)) return frozen.PeriapsisAltitude;
            if (aerobrakeUseOrbitPeriapsis) return encounter.ClosestAltitude;
            return aerobrakePeriapsisHeightKm * 1000.0;
        }

        private static bool TryGetFrozenEstimate(CelestialEncounter encounter, out FrozenEncounterEstimate frozen)
        {
            if (frozenEncounterEstimate is { } held && IsFrozenEncounter(held, encounter))
            {
                frozen = held;
                return true;
            }
            frozen = default;
            return false;
        }

        private static bool IsFrozenEncounter(FrozenEncounterEstimate frozen, CelestialEncounter encounter) =>
            ReferenceEquals(frozen.Encounter.Celestial, encounter.Celestial) && frozen.Encounter.ClosestApproachTime.Equals(encounter.ClosestApproachTime);

        // Keyed by encounter index in the list drawn each frame; an entry is reused only while its inputs still match that encounter.
        private static readonly Dictionary<int, RefinedAerobrakeEstimate> refinedAerobrakeEstimates = new Dictionary<int, RefinedAerobrakeEstimate>();

        // Specific angular momentum (m²/s) of the current orbit. Closest approach is tangential, so distance × speed holds for both real and estimated encounters.
        private static double ComputeSpecificAngularMomentum(CelestialEncounter encounter) =>
            encounter.ClosestDistance * encounter.SpeedAtClosestApproach;

        // Specific energy of the orbit with angular momentum currentAngularMomentum and periapsis at periapsisRadius. In realtime that is the current orbit
        // reshaped; in slider mode it is the post-burn orbit. The difference from the current energy is the burn's specific energy change.
        private static double ComputeEntryEnergy(double mu, double currentAngularMomentum, double periapsisRadius) =>
            0.5 * currentAngularMomentum * currentAngularMomentum / (periapsisRadius * periapsisRadius) - mu / periapsisRadius;

        // Slider-mode burn that leaves an orbit with its periapsis at the slider height. Infeasible plans have NaN fields.
        // AngularMomentum and SpecificEnergy describe the post-burn orbit. BurnAltitude is above the surface.
        // BurnTime and DeltaVVlf (vehicle-local: X prograde, Y normal, Z outward) give the burn that the Plan button adds to the flight plan.
        private readonly record struct CourseChangePlan(bool Feasible, double AngularMomentum, double SpecificEnergy, double DeltaV, double BurnAltitude, double Eccentricity,
            UniverseTime BurnTime, double3 DeltaVVlf);

        private static readonly CourseChangePlan InfeasibleCourseChange = new CourseChangePlan(false, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN,
            UniverseTime.Zero, new double3(double.NaN, double.NaN, double.NaN));

        // Angular momentum (m²/s) used by the estimate. Realtime keeps the live orbit (courseChange is null). Slider mode uses the immediate-burn orbit.
        private static bool TryGetEstimateAngularMomentum(PhysicalAtmosphere atmosphere, CelestialEncounter encounter, double periapsisAltitude, out double angularMomentum, out CourseChangePlan? courseChange) =>
            TryGetEstimateAngularMomentum(atmosphere, encounter, periapsisAltitude, frozenEncounterEstimate, aerobrakeUseOrbitPeriapsis, immediateBurnState, out angularMomentum, out courseChange);

        // Same as above, with the estimate state passed in so the impact search can run on a snapshot off the UI thread.
        private static bool TryGetEstimateAngularMomentum(PhysicalAtmosphere atmosphere, CelestialEncounter encounter, double periapsisAltitude, FrozenEncounterEstimate? frozenHeld, bool useOrbitPeriapsis, ImmediateBurnState burn, out double angularMomentum, out CourseChangePlan? courseChange)
        {
            if (frozenHeld is { } frozen && IsFrozenEncounter(frozen, encounter) && frozen.PeriapsisAltitude == periapsisAltitude)
            {
                if (frozen.Plan is not { } heldPlan)
                {
                    angularMomentum = ComputeSpecificAngularMomentum(encounter);
                    courseChange = null;
                    return true;
                }
                angularMomentum = heldPlan.AngularMomentum;
                courseChange = heldPlan;
                return heldPlan.Feasible;
            }
            if (useOrbitPeriapsis)
            {
                angularMomentum = ComputeSpecificAngularMomentum(encounter);
                courseChange = null;
                return true;
            }
            CourseChangePlan plan = ComputeImmediateBurn(atmosphere, encounter, periapsisAltitude, burn);
            angularMomentum = plan.AngularMomentum;
            courseChange = plan;
            return plan.Feasible;
        }

        // Cheapest burn from the vehicle's current position onto an orbit with periapsis at periapsisAltitude. The burn is immediate, so only the post-burn
        // eccentricity is searched. Only the body the vehicle is orbiting now can be estimated.
        private static CourseChangePlan ComputeImmediateBurn(PhysicalAtmosphere atmosphere, CelestialEncounter encounter, double periapsisAltitude, ImmediateBurnState burn)
        {
            if (burn.Parent == null || !ReferenceEquals(burn.Parent, encounter.Celestial)) return InfeasibleCourseChange;

            double mu = ((IParentBody)encounter.Celestial).Mu;
            double radius = encounter.Celestial.MeanRadius;
            double periapsisRadius = radius + periapsisAltitude;
            double burnRadius = burn.Radius;
            if (!(mu > 0) || !(burnRadius >= radius + atmosphere.Height) || !(periapsisRadius < burnRadius)) return InfeasibleCourseChange;

            // Delta-v (m/s) of a burn at the current position onto an orbit with eccentricity e2. NaN when that position is not on the orbit.
            double DeltaVAt(double e2)
            {
                double semiLatusRectum = periapsisRadius * (1.0 + e2);
                double radiusRatio = semiLatusRectum / burnRadius - 1.0;
                double postRadialSquared = mu / semiLatusRectum * (e2 * e2 - radiusRatio * radiusRatio);
                if (!(postRadialSquared >= 0)) return double.NaN;
                // The post-burn radial speed can point either way at the burn point; take the cheaper sign.
                double postRadial = Math.Sqrt(postRadialSquared);
                double deltaRadial = Math.Min(Math.Abs(burn.RadialSpeed - postRadial), Math.Abs(burn.RadialSpeed + postRadial));
                double deltaTangential = (Math.Sqrt(mu * semiLatusRectum) - burn.AngularMomentum) / burnRadius;
                return Math.Sqrt(deltaRadial * deltaRadial + deltaTangential * deltaTangential);
            }

            const int eccentricitySamples = 48;
            double logMinEccentricity = Math.Log(1e-3), logMaxEccentricity = Math.Log(100.0);
            double step = (logMaxEccentricity - logMinEccentricity) / (eccentricitySamples - 1);
            double bestLogEccentricity = logMinEccentricity, bestDeltaV = double.PositiveInfinity;
            for (int i = 0; i < eccentricitySamples; i++)
            {
                double logEccentricity = logMinEccentricity + i * step;
                double deltaV = DeltaVAt(Math.Exp(logEccentricity));
                if (deltaV < bestDeltaV)
                {
                    bestDeltaV = deltaV;
                    bestLogEccentricity = logEccentricity;
                }
            }
            if (double.IsPositiveInfinity(bestDeltaV)) return InfeasibleCourseChange;

            // Local 1D search around the best grid point, halving the step when neither neighbour improves.
            for (int iteration = 0; iteration < 24 && step > 1e-6; iteration++)
            {
                double left = Math.Max(logMinEccentricity, bestLogEccentricity - step);
                double right = Math.Min(logMaxEccentricity, bestLogEccentricity + step);
                double leftDeltaV = DeltaVAt(Math.Exp(left)), rightDeltaV = DeltaVAt(Math.Exp(right));
                if (leftDeltaV < bestDeltaV && leftDeltaV <= rightDeltaV)
                {
                    bestDeltaV = leftDeltaV;
                    bestLogEccentricity = left;
                }
                else if (rightDeltaV < bestDeltaV)
                {
                    bestDeltaV = rightDeltaV;
                    bestLogEccentricity = right;
                }
                else
                {
                    step *= 0.5;
                }
            }

            double eccentricity = Math.Exp(bestLogEccentricity);
            double postAngularMomentum = Math.Sqrt(mu * periapsisRadius * (1.0 + eccentricity));

            // Signed components at the chosen eccentricity, with the same radial sign choice as DeltaVAt.
            double semiLatusRectumBest = periapsisRadius * (1.0 + eccentricity);
            double bestRadiusRatio = semiLatusRectumBest / burnRadius - 1.0;
            double bestPostRadial = Math.Sqrt(Math.Max(0.0, mu / semiLatusRectumBest * (eccentricity * eccentricity - bestRadiusRatio * bestRadiusRatio)));
            double outwardPlus = bestPostRadial - burn.RadialSpeed, outwardMinus = -bestPostRadial - burn.RadialSpeed;
            double outward = Math.Abs(outwardPlus) <= Math.Abs(outwardMinus) ? outwardPlus : outwardMinus;
            double tangentialSpeed = burn.AngularMomentum / burnRadius;
            double tangentialBurn = Math.Sqrt(mu * semiLatusRectumBest) / burnRadius - tangentialSpeed;
            // VLF X is along the velocity, not the horizontal, so the radial and tangential changes are rotated into that frame.
            double burnSpeed = Math.Sqrt(burn.RadialSpeed * burn.RadialSpeed + tangentialSpeed * tangentialSpeed);
            double alongVelocity = burn.RadialSpeed / burnSpeed, alongHorizontal = tangentialSpeed / burnSpeed;
            double prograde = outward * alongVelocity + tangentialBurn * alongHorizontal;
            double vlfZ = outward * alongHorizontal - tangentialBurn * alongVelocity;

            return new CourseChangePlan(true, postAngularMomentum, ComputeEntryEnergy(mu, postAngularMomentum, periapsisRadius), bestDeltaV,
                burnRadius - radius, eccentricity, burn.Time, new double3(prograde, 0.0, vlfZ));
        }

        // q (Pa) at the periapsis of the estimated orbit. NaN when that periapsis cannot exist with its angular momentum.
        private static double ComputePeriapsisDynamicPressure(PhysicalAtmosphere atmosphere, CelestialEncounter encounter, double periapsisAltitude) =>
            ComputePeriapsisState(atmosphere, encounter, periapsisAltitude).DynamicPressure;

        // Speed (m/s) and q (Pa) at the periapsis of the estimated orbit; both NaN when that periapsis cannot exist.
        private static (double Speed, double DynamicPressure) ComputePeriapsisState(PhysicalAtmosphere atmosphere, CelestialEncounter encounter, double periapsisAltitude)
        {
            if (!TryGetEstimateAngularMomentum(atmosphere, encounter, periapsisAltitude, out double angularMomentum, out _)) return (double.NaN, double.NaN);
            double mu = ((IParentBody)encounter.Celestial).Mu;
            double radius = encounter.Celestial.MeanRadius;
            double periapsisRadius = radius + periapsisAltitude;
            if (periapsisRadius > angularMomentum * angularMomentum / mu) return (double.NaN, double.NaN);
            double entryEnergy = ComputeEntryEnergy(mu, angularMomentum, periapsisRadius);
            double speed = Math.Sqrt(Math.Max(0.0, 2.0 * (entryEnergy + mu / periapsisRadius)));
            return (speed, ComputeDynamicPressure(atmosphere, mu, radius, entryEnergy, periapsisAltitude));
        }

        // Only reads the vehicle's flight plan; results go into the mod-owned list.
        private static void CollectCelestialEncounters(Vehicle vehicle, List<CelestialEncounter> results)
        {
            results.Clear();
            immediateBurnState = default;
            liveBurnState = default;
            if (!vehicle.HasOrbit()) return;

            List<PatchedConic> patches = vehicle.FlightPlan.Patches;
            if (patches.Count == 0) return;

            UniverseTime now = Universe.GetElapsedTime();
            liveBurnState = immediateBurnState = ComputeImmediateBurnState(patches[0].Orbit, now);

            if (patches[0].Orbit.Parent is Celestial currentBody)
                TryAddPeriapsisEncounter(patches[0], currentBody, now, isCurrentBody: true, results);

            UpdateFrozenEncounter(now, vehicle.GetBarometricAltitude(), results);

            // Every later patch orbiting a celestial is checked, regardless of the vehicle's current SOI. The game only
            // lists bodies that are children of a patch's primary in Encounters, so SOI exits (e.g. leaving a moon into
            // its planet) would otherwise be missed.
            for (int i = 1; i < patches.Count; i++)
            {
                if (patches[i].Orbit.Parent is Celestial patchBody)
                    TryAddPeriapsisEncounter(patches[i], patchBody, now, isCurrentBody: false, results);
            }

            for (int i = 0; i < patches.Count; i++)
            {
                PatchedConic patch = patches[i];
                PatchedConic? nextPatch = i + 1 < patches.Count ? patches[i + 1] : null;

                foreach (Encounter encounter in patch.Encounters)
                {
                    if (encounter.Body is not Celestial celestial) continue;

                    // Already covered by the periapsis of the patch that follows the SOI encounter.
                    if (nextPatch != null
                        && nextPatch.StartTransition == PatchTransition.Encounter
                        && nextPatch.Orbit.Parent is Celestial nextParent
                        && nextParent.Hash.Equals(encounter.BodyHash))
                    {
                        continue;
                    }

                    TryAddEstimatedEncounter(patch, encounter, celestial, now, results);
                }
            }
        }

        // Holds the estimate from the last frame above the barometric cutoff until the pass ends. Starts only once the vehicle drops below that cutoff.
        // While frozen, the current-body entry and immediate-burn state are replaced with the frozen copies so nothing below the energy readout moves.
        private static void UpdateFrozenEncounter(UniverseTime now, double barometricAltitude, List<CelestialEncounter> results)
        {
            if (!aerobrakeFreezeDuringEncounter)
            {
                frozenEncounterEstimate = null;
                return;
            }

            ImmediateBurnState live = liveBurnState;
            int currentIndex = results.FindIndex(encounter => encounter.IsCurrentBody);

            if (frozenEncounterEstimate is { } frozen)
            {
                if (!ShouldReleaseFreeze(live, frozen.Encounter))
                {
                    if (currentIndex >= 0) results[currentIndex] = frozen.Encounter;
                    else results.Insert(0, frozen.Encounter);
                    immediateBurnState = frozen.Burn;
                    return;
                }
                frozenEncounterEstimate = null;
                lastPrePassStates.Remove(frozen.Encounter.Celestial);
            }

            if (currentIndex < 0) return;
            CelestialEncounter current = results[currentIndex];
            PhysicalAtmosphere? atmosphere = current.Celestial.GetPhysicalAtmosphere();
            if (atmosphere == null || !IsInboundToPeriapsis(live, current, now)) return;

            // Above the barometric cutoff, keep the latest pre-pass state so the freeze can hold it.
            if (barometricAltitude >= atmosphere.Height)
            {
                if (TryBuildPrePassState(atmosphere, current, live, out FrozenEncounterEstimate prePass))
                    lastPrePassStates[current.Celestial] = prePass;
                return;
            }

            // Below the cutoff, freeze the state captured just above it for this same encounter.
            if (!lastPrePassStates.TryGetValue(current.Celestial, out FrozenEncounterEstimate pre)
                || !IsSameEncounterTime(pre.Encounter.ClosestApproachTime, current.ClosestApproachTime)) return;

            RefinedAerobrakeEstimate? lastShown = lastPreEncounterEstimates.TryGetValue(current.Celestial, out RefinedAerobrakeEstimate last)
                && IsSameEncounterTime(last.ClosestApproachTime, current.ClosestApproachTime) ? last : null;
            frozenEncounterEstimate = pre with { Refined = lastShown };
        }

        // Pre-pass state for the current encounter: the live encounter in realtime, or the immediate burn to the slider periapsis in slider mode.
        private static bool TryBuildPrePassState(PhysicalAtmosphere atmosphere, CelestialEncounter current, ImmediateBurnState live, out FrozenEncounterEstimate prePass)
        {
            if (aerobrakeUseOrbitPeriapsis)
            {
                prePass = new FrozenEncounterEstimate(current, live, null, current.ClosestAltitude, null);
                return true;
            }
            double periapsisAltitude = aerobrakePeriapsisHeightKm * 1000.0;
            CourseChangePlan plan = ComputeImmediateBurn(atmosphere, current, periapsisAltitude, immediateBurnState);
            prePass = new FrozenEncounterEstimate(current, live, plan, periapsisAltitude, null);
            return plan.Feasible;
        }

        // Realtime closest-approach times are recomputed from the live patch each frame and can drift slightly, so pass matching allows a small tolerance.
        private static bool IsSameEncounterTime(UniverseTime a, UniverseTime b) => Math.Abs((a - b).Seconds()) < 2.0;

        // Inbound with periapsis still ahead, on the body the vehicle is orbiting.
        private static bool IsInboundToPeriapsis(ImmediateBurnState live, CelestialEncounter current, UniverseTime now) =>
            ReferenceEquals(live.Parent, current.Celestial) && !(current.ClosestApproachTime < now) && live.RadialSpeed < 0;


        // The pass ends when the vehicle leaves the body's SOI, impacts or lands, or leaves the atmosphere outbound after periapsis.
        private static bool ShouldReleaseFreeze(ImmediateBurnState live, CelestialEncounter frozen)
        {
            if (!ReferenceEquals(live.Parent, frozen.Celestial)) return true;
            if (live.Radius <= frozen.Celestial.MeanRadius) return true;
            PhysicalAtmosphere? atmosphere = frozen.Celestial.GetPhysicalAtmosphere();
            double top = frozen.Celestial.MeanRadius + (atmosphere?.Height ?? 0.0);
            return live.RadialSpeed >= 0 && live.Radius > top;
        }

        private static void TryAddPeriapsisEncounter(PatchedConic patch, Celestial celestial, UniverseTime now, bool isCurrentBody, List<CelestialEncounter> results)
        {
            Orbit orbit = patch.Orbit;
            UniverseTime searchFrom = UniverseTime.Max(now, patch.StartTime);
            UniverseTime? periapsisTime = orbit.GetNextPeriapsisTime(searchFrom);
            if (!periapsisTime.HasValue) return;

            UniverseTime time = periapsisTime.Value;
            // Hyperbolic periapsis already behind us.
            if (time < searchFrom) return;
            // Patch ends (burn/escape) before reaching periapsis; impacts are kept and show a negative altitude.
            if (!patch.EndTime.IsEndOfTime() && time > patch.EndTime && patch.EndTransition != PatchTransition.Impact) return;

            foreach (CelestialEncounter existing in results)
            {
                if (existing.Celestial == celestial && existing.ClosestApproachTime.Equals(time)) return;
            }

            double speed = orbit.GetVelocityCciAt(time).Length();
            double distance = orbit.Periapsis;
            double energy = 0.5 * speed * speed - orbit.Mu / distance;
            StateVectors state = orbit.GetStateVectorsAt(time);
            double spin = ComputeAtmosphereSpinRate(celestial, state.PositionCci, state.VelocityCci);

            results.Add(new CelestialEncounter(celestial, celestial.Id.ToString(), time, distance, distance - celestial.MeanRadius, speed, energy, spin, isCurrentBody, IsEstimate: false));
        }

        // Spin of the celestial projected on the orbit normal of the relative state (positive = prograde orbit direction).
        private static double ComputeAtmosphereSpinRate(Celestial celestial, double3 relativePosition, double3 relativeVelocity)
        {
            double3 normal = double3.Cross(relativePosition, relativeVelocity);
            double normalLength = normal.Length();
            if (!(normalLength > 0)) return 0;
            return double3.Dot(((IParentBody)celestial).GetAngularVelocityCci(), normal / normalLength);
        }

        // Fallback when the flight plan has no patch inside the body's SOI: use the encounter time and
        // patch the gravity-free relative speed with vis-viva to estimate speed at the closest distance.
        private static void TryAddEstimatedEncounter(PatchedConic patch, Encounter encounter, Celestial celestial, UniverseTime now, List<CelestialEncounter> results)
        {
            UniverseTime time = encounter.GameTime;
            if (time < now) return;
            if (celestial.Orbit.Parent != patch.Orbit.Parent) return;

            StateVectors vehicleState = patch.Orbit.GetStateVectorsAt(time);
            StateVectors bodyState = celestial.Orbit.GetStateVectorsAt(time);
            double3 relativeVelocity = vehicleState.VelocityCci - bodyState.VelocityCci;
            double relativeSpeed = relativeVelocity.Length();

            double mu = ((IParentBody)celestial).Mu;
            double distance = encounter.ClosestDistance;
            double energy = 0.5 * relativeSpeed * relativeSpeed;
            double speed = Math.Sqrt(relativeSpeed * relativeSpeed + 2.0 * mu / distance);
            double spin = ComputeAtmosphereSpinRate(celestial, vehicleState.PositionCci - bodyState.PositionCci, relativeVelocity);

            results.Add(new CelestialEncounter(celestial, celestial.Id.ToString(), time, distance, distance - celestial.MeanRadius, speed, energy, spin, IsCurrentBody: false, IsEstimate: true));
        }


        // Simulates the pass with two-body gravity and quadratic drag, in the plane of the conic with the given angular momentum and has
        // a periapsis at periapsisAltitude (see ComputeEntryEnergy). It starts where that conic crosses the atmosphere top on the inbound leg and stops on
        // leaving the atmosphere or impacting. CdA/m also accounts for optional RCS mass loss at each RK4 stage.
        // The air co-rotates about the orbit normal at atmosphereSpinRate (rad/s), so drag uses velocity relative to the air.
        // physicsStepSeconds is the game's physics step used by its drag saturation (see DragAcceleration).
        private static AerobrakePassResult SimulateAerobrakePass(PhysicalAtmosphere atmosphere, double mu, double radius, double currentAngularMomentum, double periapsisAltitude, AerobrakeAxisInput axis,
            double atmosphereSpinRate, double physicsStepSeconds, double stepFractionOfHeight)
        {
            const int maxSteps = 200000;
            // Step size is a fraction of the atmosphere height over the entry speed, which resolves the density change near periapsis.

            double top = radius + atmosphere.Height;
            double periapsisRadius = radius + periapsisAltitude;
            // A periapsis beyond the current orbit's semi-latus rectum cannot exist with the kept angular momentum.
            if (periapsisRadius > currentAngularMomentum * currentAngularMomentum / mu)
                return new AerobrakePassResult(0, 0, 0, 0, 0, double.NaN, false, false);

            double entryEnergy = ComputeEntryEnergy(mu, currentAngularMomentum, periapsisRadius);
            double periapsisSpeedSquared = 2.0 * (entryEnergy + mu / periapsisRadius);
            if (periapsisSpeedSquared <= 0 || periapsisAltitude >= atmosphere.Height)
                return new AerobrakePassResult(0, 0, 0, 0, 0, double.NaN, false, false);

            double angularMomentum = periapsisRadius * Math.Sqrt(periapsisSpeedSquared);
            double semiLatusRectum = angularMomentum * angularMomentum / mu;
            double eccentricity = Math.Sqrt(Math.Max(0.0, 1.0 + 2.0 * entryEnergy * angularMomentum * angularMomentum / (mu * mu)));
            double cosInbound = (semiLatusRectum / top - 1.0) / eccentricity;
            // Outside [-1, 1] the atmosphere top is beyond apoapsis or the orbit is circular, so the vehicle never reaches it.
            if (eccentricity < 1e-9 || cosInbound < -1.0 || cosInbound > 1.0)
                return new AerobrakePassResult(0, 0, 0, 0, 0, double.NaN, false, false);

            double trueAnomaly = -Math.Acos(cosInbound);
            double cosNu = cosInbound;
            double sinNu = Math.Sin(trueAnomaly);
            double sqrtMuOverP = Math.Sqrt(mu / semiLatusRectum);
            double radialSpeed = sqrtMuOverP * eccentricity * sinNu;
            double tangentialSpeed = sqrtMuOverP * (1.0 + eccentricity * cosNu);

            double x = top * cosNu;
            double y = top * sinNu;
            double vx = radialSpeed * cosNu - tangentialSpeed * sinNu;
            double vy = radialSpeed * sinNu + tangentialSpeed * cosNu;

            (double, double) DragAcceleration(double px, double py, double qx, double qy, double elapsedSeconds)
            {
                double distance = Math.Sqrt(px * px + py * py);
                double altitude = distance - radius;
                if (altitude >= atmosphere.Height) return (0.0, 0.0);
                double relativeX = qx + atmosphereSpinRate * py;
                double relativeY = qy - atmosphereSpinRate * px;
                double speed = Math.Sqrt(relativeX * relativeX + relativeY * relativeY);
                double density = atmosphere.ComputeDensityAtAltitude(ClampToAtmosphere(atmosphere, altitude));
                double drag = 0.5 * density * speed * axis.CdAOverMassAt(altitude, speed, elapsedSeconds);

                // The game's ComputeDragSaturation, 1 / (1 + F·dt / (m·v)), with F / m = drag × v, reduces to 1 / (1 + drag × dt).
                double saturation = 1.0 / (1.0 + drag * physicsStepSeconds);
                double dragX = -drag * saturation * relativeX;
                double dragY = -drag * saturation * relativeY;
                return (dragX, dragY);
            }

            // Lift from a held attitude. The body is held on a fixed inertial axis, so the air meets it at angle α between the
            // inertial velocity and the air-relative velocity. Lift = q × projected area × CL_α × sin α, perpendicular to the air
            // velocity and pointing away from the body. Only applies with RCS use and a mesh, so weathervane passes are unchanged.
            // α is the idealized held-attitude angle. RCS oscillations that add to the real α are not modeled.
            (double, double) LiftAcceleration(double px, double py, double qx, double qy, double elapsedSeconds)
            {
                if (!axis.EstimateRcsUse || axis.ProjectedArea <= 0) return (0.0, 0.0);
                double distance = Math.Sqrt(px * px + py * py);
                double altitude = distance - radius;
                if (altitude >= atmosphere.Height) return (0.0, 0.0);
                double relativeX = qx + atmosphereSpinRate * py;
                double relativeY = qy - atmosphereSpinRate * px;
                double relativeSpeed = Math.Sqrt(relativeX * relativeX + relativeY * relativeY);
                double speed = Math.Sqrt(qx * qx + qy * qy);
                if (relativeSpeed <= 0 || speed <= 0) return (0.0, 0.0);

                double sinAlpha = Math.Abs(qx * relativeY - qy * relativeX) / (speed * relativeSpeed);
                double density = atmosphere.ComputeDensityAtAltitude(ClampToAtmosphere(atmosphere, altitude));
                double dynamicPressure = 0.5 * density * relativeSpeed * relativeSpeed;
                double magnitude = dynamicPressure * axis.ProjectedArea * AerobrakeRcsLiftCoefficientPerRad * sinAlpha / axis.MassAt(elapsedSeconds);

                double perpX = -relativeY / relativeSpeed;
                double perpY = relativeX / relativeSpeed;
                if (perpX * px + perpY * py < 0)
                {
                    perpX = -perpX;
                    perpY = -perpY;
                }
                return (magnitude * perpX, magnitude * perpY);
            }

            // Gravity plus drag and, with RCS holding the vehicle on OVEL, the lift from the air angle (see LiftAcceleration).
            // The last two values are the non-gravitational (drag + lift) acceleration, integrated for the vehicle's aerodynamic delta-v.
            (double, double, double, double, double, double) Derivative(double px, double py, double qx, double qy, double elapsedSeconds)
            {
                double distance = Math.Sqrt(px * px + py * py);
                double gravity = -mu / (distance * distance * distance);
                var (dragX, dragY) = DragAcceleration(px, py, qx, qy, elapsedSeconds);
                var (liftX, liftY) = LiftAcceleration(px, py, qx, qy, elapsedSeconds);
                double aeroX = dragX + liftX, aeroY = dragY + liftY;
                return (qx, qy, gravity * px + aeroX, gravity * py + aeroY, aeroX, aeroY);
            }

            double entrySpeed = Math.Sqrt(vx * vx + vy * vy);
            double dt = stepFractionOfHeight * atmosphere.Height / entrySpeed;
            double peakDynamicPressure = 0, peakDeceleration = 0, time = 0;
            double aeroDeltaVx = 0, aeroDeltaVy = 0;
            double closestRadius = double.PositiveInfinity, closestSpeed = double.NaN, closestDynamicPressure = double.NaN;
            bool entered = false, impacted = false, exited = false;

            for (int step = 0; step < maxSteps; step++)
            {
                double r = Math.Sqrt(x * x + y * y);
                if (r < radius)
                {
                    impacted = true;
                    break;
                }
                if (r < closestRadius)
                {
                    closestRadius = r;
                    closestSpeed = Math.Sqrt(vx * vx + vy * vy);
                }

                if (r < top)
                {
                    entered = true;
                    double relativeX = vx + atmosphereSpinRate * y;
                    double relativeY = vy - atmosphereSpinRate * x;
                    double relativeSpeedSquared = relativeX * relativeX + relativeY * relativeY;
                    double q = 0.5 * atmosphere.ComputeDensityAtAltitude(ClampToAtmosphere(atmosphere, r - radius)) * relativeSpeedSquared;
                    peakDynamicPressure = Math.Max(peakDynamicPressure, q);
                    // closestRadius was already set to r above if this is the lowest point so far.
                    if (r <= closestRadius)
                        closestDynamicPressure = q;
                    peakDeceleration = Math.Max(peakDeceleration, q * axis.CdAOverMassAt(r - radius, Math.Sqrt(relativeSpeedSquared), time));
                }
                else if (entered)
                {
                    exited = true;
                    break;
                }

                var (k1x, k1y, k1vx, k1vy, k1ax, k1ay) = Derivative(x, y, vx, vy, time);
                var (k2x, k2y, k2vx, k2vy, k2ax, k2ay) = Derivative(x + 0.5 * dt * k1x, y + 0.5 * dt * k1y, vx + 0.5 * dt * k1vx, vy + 0.5 * dt * k1vy, time + 0.5 * dt);
                var (k3x, k3y, k3vx, k3vy, k3ax, k3ay) = Derivative(x + 0.5 * dt * k2x, y + 0.5 * dt * k2y, vx + 0.5 * dt * k2vx, vy + 0.5 * dt * k2vy, time + 0.5 * dt);
                var (k4x, k4y, k4vx, k4vy, k4ax, k4ay) = Derivative(x + dt * k3x, y + dt * k3y, vx + dt * k3vx, vy + dt * k3vy, time + dt);
                x += dt / 6.0 * (k1x + 2.0 * k2x + 2.0 * k3x + k4x);
                y += dt / 6.0 * (k1y + 2.0 * k2y + 2.0 * k3y + k4y);
                vx += dt / 6.0 * (k1vx + 2.0 * k2vx + 2.0 * k3vx + k4vx);
                vy += dt / 6.0 * (k1vy + 2.0 * k2vy + 2.0 * k3vy + k4vy);
                aeroDeltaVx += dt / 6.0 * (k1ax + 2.0 * k2ax + 2.0 * k3ax + k4ax);
                aeroDeltaVy += dt / 6.0 * (k1ay + 2.0 * k2ay + 2.0 * k3ay + k4ay);
                time += dt;
            }

            if (!exited)
                return new AerobrakePassResult(peakDynamicPressure, peakDeceleration, 0, 0, time, double.NaN, impacted, false);

            double exitRadius = Math.Sqrt(x * x + y * y);
            double exitSpeed = Math.Sqrt(vx * vx + vy * vy);
            double exitEnergy = 0.5 * exitSpeed * exitSpeed - mu / exitRadius;
            double exitAngularMomentum = Math.Abs(x * vy - y * vx);
            double exitSemiLatusRectum = exitAngularMomentum * exitAngularMomentum / mu;
            double exitEccentricity = Math.Sqrt(Math.Max(0.0, 1.0 + 2.0 * exitEnergy * exitAngularMomentum * exitAngularMomentum / (mu * mu)));
            // Valid for ellipses and hyperbolas alike: periapsis radius = p / (1 + e).
            double periapsisAltitudeAfter = exitSemiLatusRectum / (1.0 + exitEccentricity) - radius;
            double apoapsisAltitude = double.NaN;
            if (exitEnergy < 0)
            {
                double semiMajorAxis = -mu / (2.0 * exitEnergy);
                apoapsisAltitude = semiMajorAxis * (1.0 + exitEccentricity) - radius;
            }

            return new AerobrakePassResult(peakDynamicPressure, peakDeceleration, entrySpeed - exitSpeed, entryEnergy - exitEnergy, time, apoapsisAltitude, false, true, periapsisAltitudeAfter,
                closestRadius - radius, closestSpeed, closestDynamicPressure, exitSemiLatusRectum, exitEccentricity, Math.Sqrt(aeroDeltaVx * aeroDeltaVx + aeroDeltaVy * aeroDeltaVy));
        }

        // Runs the trajectory simulation at the selected periapsis height, only for the selected axes. Unselected axes are skipped entirely.
        private static RefinedAerobrakeEstimate? RefineAerobrakeEstimate(CelestialEncounter encounter, double periapsisAltitude, AerobrakeAxisInput[] inputs, double atmosphereSpinRate, double physicsStepSeconds, AerobrakeGrid grid)
        {
            PhysicalAtmosphere? atmosphere = encounter.Celestial.GetPhysicalAtmosphere();
            if (atmosphere == null || !(atmosphere.Height > 0)) return null;

            if (!TryGetEstimateAngularMomentum(atmosphere, encounter, periapsisAltitude, out double angularMomentum, out CourseChangePlan? courseChange)) return null;

            double mu = ((IParentBody)encounter.Celestial).Mu;
            double radius = encounter.Celestial.MeanRadius;
            RefinedAerobrakeAxis[] axes = new RefinedAerobrakeAxis[inputs.Length];
            for (int i = 0; i < axes.Length; i++)
            {
                axes[i] = inputs[i].Selected
                    ? new RefinedAerobrakeAxis(AerobrakeAxisLabel(i), true, periapsisAltitude,
                        SimulateAerobrakePass(atmosphere, mu, radius, angularMomentum, periapsisAltitude, inputs[i], atmosphereSpinRate, physicsStepSeconds, grid.StepFractionOfHeight))
                    : new RefinedAerobrakeAxis(aerobrakeAxisNames[i], false, double.NaN, default);
            }

            return new RefinedAerobrakeEstimate(encounter.Celestial, atmosphere, mu, radius, encounter.ClosestApproachTime, periapsisAltitude, encounter.SpecificOrbitalEnergy, angularMomentum, atmosphereSpinRate, physicsStepSeconds, grid, (int[])aerobrakeAxisDirections.Clone(), (AerobrakeAxisInput[])inputs.Clone(), axes)
            {
                UsesOrbitPeriapsis = aerobrakeUseOrbitPeriapsis,
                CurrentAngularMomentum = ComputeSpecificAngularMomentum(encounter),
                CourseChange = courseChange
            };
        }

        // Keeps altitude queries inside the atmosphere's table range; the game's lookup faults outside [0, Height].
        private static double ClampToAtmosphere(PhysicalAtmosphere atmosphere, double altitude)
        {
            double top = atmosphere.Height;
            return Math.Clamp(altitude, 0.0, top);
        }

        // q (Pa) at a periapsis altitude, with speed from the trajectory's specific orbital energy (vis-viva).
        private static double ComputeDynamicPressure(PhysicalAtmosphere atmosphere, double mu, double radius, double specificOrbitalEnergy, double altitude)
        {
            double speedSquared = 2.0 * (specificOrbitalEnergy + mu / (radius + altitude));
            if (speedSquared <= 0) return 0;
            return 0.5 * atmosphere.ComputeDensityAtAltitude(ClampToAtmosphere(atmosphere, altitude)) * speedSquared;
        }

        private static float ComputeMachNumber(PhysicalAtmosphere atmosphere, float speed, float altitude)
        {
            double temperature = atmosphere.ComputeTemperatureAtAltitude(ClampToAtmosphere(atmosphere, altitude));
            double speedOfSound = atmosphere.Mixture.ComputeSpeedOfSound(temperature);
            double mach = speed / speedOfSound;
            return (float)mach;
        }

        // Returns the cached refinement for this list slot only while its inputs still match the encounter, periapsis height and vehicle drag; otherwise drops it.
        private static bool TryGetCurrentRefinedAerobrakeEstimate(int encounterIndex, CelestialEncounter encounter, double periapsisAltitude, AerobrakeAxisInput[] inputs, double atmosphereSpinRate, double physicsStepSeconds, AerobrakeGrid grid, out RefinedAerobrakeEstimate estimate)
        {
            if (refinedAerobrakeEstimates.TryGetValue(encounterIndex, out estimate))
            {
                double energyScale = Math.Max(1.0, Math.Abs(encounter.SpecificOrbitalEnergy));
                PhysicalAtmosphere? atmosphere = encounter.Celestial.GetPhysicalAtmosphere();
                double angularMomentum = double.NaN;
                bool hasEstimate = atmosphere != null && TryGetEstimateAngularMomentum(atmosphere, encounter, periapsisAltitude, out angularMomentum, out _);
                double angularMomentumScale = Math.Max(1.0, Math.Abs(angularMomentum));
                // Slider mode's burn orbit shifts slightly each frame, so it reuses the cached refinement within a looser tolerance. Realtime keeps an exact match.
                double angularMomentumTolerance = aerobrakeUseOrbitPeriapsis ? 1e-6 : 1e-3;
                double spinScale = Math.Max(1e-9, Math.Abs(atmosphereSpinRate));
                bool matches = hasEstimate
                    && estimate.UsesOrbitPeriapsis == aerobrakeUseOrbitPeriapsis
                    && ReferenceEquals(estimate.Celestial, encounter.Celestial)
                    && ReferenceEquals(estimate.Atmosphere, atmosphere)
                    && estimate.Mu == ((IParentBody)encounter.Celestial).Mu
                    && estimate.Radius == encounter.Celestial.MeanRadius
                    && Math.Abs((estimate.ClosestApproachTime - encounter.ClosestApproachTime).Seconds()) < 1e-3
                    && Math.Abs(estimate.SpecificOrbitalEnergy - encounter.SpecificOrbitalEnergy) <= 1e-6 * energyScale
                    && Math.Abs(estimate.SpecificAngularMomentum - angularMomentum) <= angularMomentumTolerance * angularMomentumScale
                    && Math.Abs(estimate.AtmosphereSpinRate - atmosphereSpinRate) <= 1e-6 * spinScale
                    && estimate.PhysicsStepSeconds == physicsStepSeconds
                    && estimate.Grid == grid
                    && estimate.AxisDirections.AsSpan().SequenceEqual(aerobrakeAxisDirections)
                    && estimate.PeriapsisAltitude == periapsisAltitude
                    && estimate.Inputs.AsSpan().SequenceEqual(inputs);
                if (matches) return true;
                refinedAerobrakeEstimates.Remove(encounterIndex);
            }
            estimate = default;
            return false;
        }

        // Reuses the cached refinement while its inputs match; otherwise simulates again and caches the new result.
        private static RefinedAerobrakeEstimate? GetRefinedAerobrakeEstimate(int encounterIndex, CelestialEncounter encounter, double periapsisAltitude, AerobrakeAxisInput[] inputs, double atmosphereSpinRate, double physicsStepSeconds, AerobrakeGrid grid)
        {
            if (TryGetCurrentRefinedAerobrakeEstimate(encounterIndex, encounter, periapsisAltitude, inputs, atmosphereSpinRate, physicsStepSeconds, grid, out RefinedAerobrakeEstimate cached)) return cached;

            RefinedAerobrakeEstimate? refined = RefineAerobrakeEstimate(encounter, periapsisAltitude, inputs, atmosphereSpinRate, physicsStepSeconds, grid);
            if (refined.HasValue) refinedAerobrakeEstimates[encounterIndex] = refined.Value;
            else refinedAerobrakeEstimates.Remove(encounterIndex);
            return refined;
        }

        // Last estimate computed for each body before any pass, so a pass can freeze on the values shown just before it started.
        private static readonly Dictionary<Celestial, RefinedAerobrakeEstimate> lastPreEncounterEstimates = new Dictionary<Celestial, RefinedAerobrakeEstimate>();
        private static readonly Dictionary<Celestial, FrozenEncounterEstimate> lastPrePassStates = new Dictionary<Celestial, FrozenEncounterEstimate>();

        // While no pass is frozen, computes the estimate and remembers it. During a frozen pass, returns the estimate held when the pass started.
        private static RefinedAerobrakeEstimate? GetDisplayedAerobrakeEstimate(Vehicle vessel, int encounterIndex, CelestialEncounter encounter, PhysicalAtmosphere atmosphere, double periapsisAltitude, double mass)
        {
            bool isFrozen = TryGetFrozenEstimate(encounter, out FrozenEncounterEstimate frozen);
            if (isFrozen && frozen.Refined is { } held) return held;

            AerobrakeGrid grid = GetAerobrakeGrid();
            AerobrakeAxisInput[] axisInputs = BuildAerobrakeAxisInputs(vessel, atmosphere, mass, grid);
            // string dragModel = GetVehicleAeroSurface(vessel) != null ? "game surface flow (aero mesh)"
            //     : "directional CdA + skin term (no aero mesh)";
            // ImGui.Text($"      Drag model: {dragModel}");
            RefinedAerobrakeEstimate? refined = GetRefinedAerobrakeEstimate(encounterIndex, encounter, periapsisAltitude, axisInputs, encounter.AtmosphereSpinRate, AerobrakePhysicsStepSeconds, grid);
            if (!refined.HasValue) return null;

            if (isFrozen) frozenEncounterEstimate = frozen with { Refined = refined.Value };
            else lastPreEncounterEstimates[encounter.Celestial] = refined.Value;
            return refined;
        }

        // Button and result label for an axis, e.g. "+X", "-Y" or "Z off".
        private static string AerobrakeAxisLabel(int axisIndex)
        {
            int direction = aerobrakeAxisDirections[axisIndex];
            string name = aerobrakeAxisNames[axisIndex];
            return direction switch
            {
                1 => "+" + name,
                -1 => "-" + name,
                _ => name + " off",
            };
        }

        private static void DrawRefinedAerobrakeEstimate(RefinedAerobrakeEstimate estimate, int encounterIndex, CelestialEncounter encounter, PhysicalAtmosphere atmosphere)
        {
            double mu = ((IParentBody)encounter.Celestial).Mu;
            double radius = encounter.Celestial.MeanRadius;
            double periapsisAltitude = estimate.PeriapsisAltitude;


            double periapsisRadius = radius + periapsisAltitude;
            double entryEnergy = ComputeEntryEnergy(mu, estimate.SpecificAngularMomentum, periapsisRadius);
            double periapsisSpeed = Math.Sqrt(Math.Max(0.0, 2.0 * (entryEnergy + mu / periapsisRadius)));
            float machNumber = ComputeMachNumber(atmosphere, (float)periapsisSpeed, (float)periapsisAltitude);
            string heightSource = estimate.UsesOrbitPeriapsis ? "Orbit/plan periapsis" : "Slider periapsis";

            // total energy change needed in MJ (megajoules)
            double energyChange = entryEnergy - encounter.SpecificOrbitalEnergy;
            Vehicle? vessel = Program.ControlledVehicle;
            double? energyChangeTotal = vessel is null ? null : (energyChange * vessel.TotalMass) / 1e6;
            //ImGui.Text($"      Pre-encounter energy change required: {energyChange / 1e6:N3} MJ/kg ({energyChangeTotal:N3} MJ total)");

            if (estimate.CourseChange is { } course)
            {
                string postOrbit = entryEnergy > 1e3 ? "hyperbolic" : entryEnergy < -1e3 ? "elliptic" : "parabolic";
                ImGui.Text($"      Course change required: {course.DeltaV:N1} m/s burn dv");
                ImGui.SameLine();
                bool canPlan = course.Feasible && vessel is not null;
                ImGui.BeginDisabled(!canPlan);
                if (ImGui.Button(new ImString($"Plan##aerobrakePlan{encounterIndex}")) && vessel is not null)
                {
                    planStatusBody = encounter.Celestial;
                    TryPlanCourseChangeBurn(vessel, encounter, atmosphere, periapsisAltitude, out plannedCourseChangeBurn, out planStatus);
                }
                ImGui.EndDisabled();
                ImGui.SameLine();
                ImGui.Text($" / Post-burn orbit: {postOrbit}");
            }
            if (planStatus.Length > 0 && ReferenceEquals(planStatusBody, encounter.Celestial))
            {
                ImGui.Text($"      Plan: {planStatus}");
                ImGui.SameLine();
                if (ImGui.Button(new ImString($"Remove##aerobrakePlanRemove{encounterIndex}")))
                {
                    if (plannedCourseChangeBurn is null)
                    {
                        planStatus = string.Empty;
                    }
                    else if (vessel is null)
                        planStatus = "No controlled vehicle.";
                    else if (FlightComputerBurnPlanner.TryRemoveBurn(vessel, plannedCourseChangeBurn, out planStatus))
                        plannedCourseChangeBurn = null;
                }
            }
            if (periapsisAltitude >= atmosphere.Height)
            {
                ImGui.Text($"      Periapsis at {periapsisAltitude / 1000.0:N1} km is above the atmosphere");
                return;
            }

            ImGui.Text($"      {heightSource} {periapsisAltitude / 1000.0:N1} km");

            ImGui.NewLine();

            // One of six orientations (+X, -X, +Y, -Y, +Z, -Z) can be selected at a time; clicking the selected one clears it.
            ImGui.Text("      Drag direction: ");
            for (int i = 0; i < aerobrakeAxisDirections.Length; i++)
            {
                foreach (int direction in new[] { 1, -1 })
                {
                    ImGui.SameLine();
                    int axisIndex = i;
                    int buttonDirection = direction;
                    bool isSelected = aerobrakeAxisDirections[i] == direction;
                    string buttonLabel = (direction > 0 ? "+" : "-") + aerobrakeAxisNames[i];
                    DrawToggleButton($"{buttonLabel}##AerobrakeAxis{aerobrakeAxisNames[i]}{direction}{encounterIndex}", isSelected, () =>
                    {
                        Array.Clear(aerobrakeAxisDirections);
                        if (!isSelected) aerobrakeAxisDirections[axisIndex] = buttonDirection;
                    });
                }
            }
            ImGui.SameLine();
            DrawToggleButton($"Show Selected Axis##AerobrakeAxisShow{encounterIndex}", AerobrakeAxisRenderer.ShowSelectedAxis,
                () => AerobrakeAxisRenderer.ShowSelectedAxis = !AerobrakeAxisRenderer.ShowSelectedAxis);

            if (TryGetFrozenEstimate(encounter, out _))
                ImGui.TextColored(in ConsoleStyle.Danger, "      Estimates frozen during encounter");

            if (estimate.Axes.All(axis => !axis.Selected))
            {
                ImGui.Text("      No drag direction selected");
                return;
            }

            for (int i = 0; i < estimate.Axes.Length; i++)
            {
                RefinedAerobrakeAxis axis = estimate.Axes[i];
                if (!axis.Selected) continue;

                string prefix = $"      {axis.Label} forward: ";
                if (axis.Pass.Impacted)
                {
                     ImGui.TextColored(in ConsoleStyle.Danger, prefix + "Decaying orbit or Impact during the pass");
                    
                    continue;
                }
                if (!axis.Pass.Completed)
                {
                     ImGui.TextColored(in ConsoleStyle.Danger, prefix + "No pass completed (periapsis unreachable or did not leave the atmosphere within the simulation limit)");
                    continue;
                }

                double peakDeceleration = axis.Pass.PeakDeceleration;
                double peakDecelerationG = peakDeceleration / 9.80665;
                string decelerationFormat = Math.Abs(peakDeceleration) < 0.01 ? "N4" : "N2";
                ImGui.Text(prefix);
                ImGui.SameLine();
                string detailsKey = $"{encounterIndex}-{aerobrakeAxisNames[i]}";
                bool showDetails = aerobrakeAxisDetailsOpen.Contains(detailsKey);
                if (ImGui.ArrowButton($"AerobrakeAxisDetails##{detailsKey}", showDetails ? ImGuiDir.Up : ImGuiDir.Down))
                {
                    if (showDetails) aerobrakeAxisDetailsOpen.Remove(detailsKey);
                    else aerobrakeAxisDetailsOpen.Add(detailsKey);
                }

                string apoapsis = double.IsNaN(axis.Pass.ApoapsisAltitude)
                    ? "unbound after exit"
                    : $"apoapsis after exit {axis.Pass.ApoapsisAltitude / 1000.0:N1} km";
                string periapsisAfter = double.IsNaN(axis.Pass.PeriapsisAltitudeAfter)
                    ? string.Empty
                    : $", periapsis after exit {axis.Pass.PeriapsisAltitudeAfter / 1000.0:N1} km";
                ImGui.Text($"          {apoapsis}{periapsisAfter}");

                bool qInKilopascals = axis.Pass.PeakDynamicPressure >= 5000.0;
                double qScale = qInKilopascals ? 1000.0 : 1.0;
                string qUnit = qInKilopascals ? "kPa" : "Pa";
                string peakQText = $"          Predicted peak q (dynamic pressure) {axis.Pass.PeakDynamicPressure / qScale:N2} {qUnit} (max {AerobrakeMaxDynamicPressure / qScale:N0} {qUnit})";
                if (axis.Pass.PeakDynamicPressure >= AerobrakeMaxDynamicPressure)
                    ImGui.TextColored(in ConsoleStyle.Danger, peakQText);
                else
                    ImGui.Text(peakQText);

                if (showDetails)
                {
                    ImGui.NewLine();
                    ImGui.Text($"          Aerodynamic delta-v imparted {axis.Pass.AerodynamicDeltaV:N1} m/s");
                    ImGui.Text($"          Peak deceleration {peakDeceleration.ToString(decelerationFormat)} m/s² ({peakDecelerationG.ToString(decelerationFormat)} g)");
                    ImGui.Text($"          Speed lost {axis.Pass.SpeedLost:N1} m/s, energy lost {axis.Pass.EnergyLost / 1e6:N3} MJ/kg");
                    ImGui.Text("          Predicted maximum Mach number " + $"{machNumber:N2}");
                    // Same reference as the energy lost above: entry energy at the chosen periapsis, minus the pass loss.   
                    // a value of zero orbital energy means the orbit is just at the escape threshold.
                    // a value of negative orbital energy means the orbit is bound, while positive means the orbit is unbound.
                    double finalEnergy = entryEnergy - axis.Pass.EnergyLost;
                    ImGui.Text($"          Orbital energy MJ/kg: entry at periapsis {entryEnergy / 1e6:N3}, aerobrake loss {-axis.Pass.EnergyLost / 1e6:+0.000;-0.000;0.000}, final {finalEnergy / 1e6:N3}");
                    ImGui.Text($"          Time in atmosphere {FormatDuration(axis.Pass.Duration)}");
                    AerobrakeAxisInput input = estimate.Inputs[i];
                    if (input.EstimateRcsUse)
                    {
                        ImGui.Text($"          Estimated RCS propellant used {input.RcsPropellantUsedAt(axis.Pass.Duration):N1} kg, final mass {input.MassAt(axis.Pass.Duration):N1} kg (no net thrust)");
                        if (input.RcsRunsOutBy(axis.Pass.Duration))
                        {
                            ImGui.SameLine();
                            ImGui.TextColored(in ConsoleStyle.Danger, "(warning - rcs fuel may run out)");
                        }
                    }
                    if (!double.IsNaN(axis.Pass.ClosestAltitude))
                    {
                        ImGui.Text($"          Closest approach with drag {axis.Pass.ClosestAltitude / 1000.0:N1} km at {axis.Pass.ClosestSpeed:N1} m/s,");
                    }
                    if (!double.IsNaN(axis.Pass.ClosestAltitude))
                    {
                        // Mesh CdA varies with altitude and speed, so it is sampled at closest approach.
                        double closestCdA = input.CdAOverMassAt(axis.Pass.ClosestAltitude, axis.Pass.ClosestSpeed) * input.Mass;
                        string area = input.ProjectedArea > 0 ? $"{input.ProjectedArea:N2} m²" : "n/a (no aero mesh)";
                        string dragCoefficient = input.ProjectedArea > 0 ? $"{closestCdA / input.ProjectedArea:N3}" : "n/a";
                        ImGui.Text($"          Drag coefficient {dragCoefficient}, Projected area {area}, Cd*A {closestCdA:N2} m²");
                    }
                }
            }
        }

        // Slider max follows the tallest atmosphere among the found encounters.
        private static float GetAerobrakeHeightSliderMaxKm()
        {
            double tallestMeters = 0.0;
            foreach (CelestialEncounter encounter in selectedVesselEncounters)
            {
                PhysicalAtmosphere? atmosphere = encounter.Celestial.GetPhysicalAtmosphere();
                if (atmosphere != null && atmosphere.Height > tallestMeters) tallestMeters = atmosphere.Height;
            }
            return tallestMeters > 0.0 ? (float)(tallestMeters / 1000.0) : AerobrakeHeightSliderFallbackMaxKm;
        }

        // Slider mode cannot reach the selected periapsis during an in-atmosphere pass. Realtime is forced for that pass and held from the state the vehicle had when the pass began.
        private static void ForceRealtimeForUnreachableSliderEstimate(Vehicle vessel, double barometricAltitude)
        {
            if (forcedRealtimeEncounter is not null && !IsListedEncounter(forcedRealtimeEncounter)) forcedRealtimeEncounter = null;
            if (sliderOverrideEncounter is not null && !IsListedEncounter(sliderOverrideEncounter)) sliderOverrideEncounter = null;
            if (aerobrakeUseOrbitPeriapsis) return;

            foreach (CelestialEncounter encounter in selectedVesselEncounters)
            {
                if (!encounter.IsCurrentBody || IsSameEncounter(sliderOverrideEncounter, encounter)) continue;
                PhysicalAtmosphere? atmosphere = encounter.Celestial.GetPhysicalAtmosphere();
                if (atmosphere == null || !(barometricAltitude < atmosphere.Height) || !(vessel.Props.TotalMass > 0)) continue;
                if (TryGetEstimateAngularMomentum(atmosphere, encounter, GetAerobrakePeriapsisAltitude(encounter), out _, out _)) continue;

                aerobrakeUseOrbitPeriapsis = true;
                forcedRealtimeEncounter = encounter;
                if (aerobrakeFreezeDuringEncounter)
                {
                    // Use the realtime state captured above the cutoff when available, so the held values match the start of the pass.
                    CelestialEncounter held = encounter;
                    ImmediateBurnState burn = liveBurnState;
                    if (lastPrePassStates.TryGetValue(encounter.Celestial, out FrozenEncounterEstimate prePass) && IsSameEncounter(prePass.Encounter, encounter))
                    {
                        held = prePass.Encounter;
                        burn = prePass.Burn;
                    }
                    frozenEncounterEstimate = new FrozenEncounterEstimate(held, burn, null, held.ClosestAltitude, null);
                }
                return;
            }
        }

        // Leaves a forced realtime pass to the user. The held realtime estimate is released so slider values can show.
        private static void SwitchToSliderEntry()
        {
            if (forcedRealtimeEncounter is { } forced)
            {
                sliderOverrideEncounter = forced;
                forcedRealtimeEncounter = null;
                if (frozenEncounterEstimate is { } frozen && frozen.Plan is null && IsSameEncounter(frozen.Encounter, forced))
                    frozenEncounterEstimate = null;
                // Without this, the freeze would restore the realtime pre-pass state on the next frame.
                lastPrePassStates.Remove(forced.Celestial);
            }
            aerobrakeUseOrbitPeriapsis = false;
        }

        private static void DrawCelestialEncounters(Vehicle vessel)
        {
            ImGui.NewLine(); ImGui.Separator();
            PushTheFont(1.7f); ImGui.Text("Aerobrake Encounter Estimator"); PopTheFont();
            ImGui.NewLine();
            // if (ImGui.Button("Force refresh aerobrake inputs"))
            // {
            //     RefreshSelectedVesselState();
            //     ClearVesselEncounterCaches();
            //     GetAerobrakeHistory(vessel).Predictions.Clear();
            //     CollectCelestialEncounters(vessel, selectedVesselEncounters);
            // }
            //DrawAerobrakeLogControls(vessel);
            //ImGui.Separator();

            // Like done below, creates an arrow button toggle to show or hide, but this time for notes
            
            if (ImGui.ArrowButton("##ShowNotes", showNotes ? ImGuiDir.Down : ImGuiDir.Right))
                showNotes = !showNotes;
            ImGui.SameLine();
            ImGui.Text("Notes");
            if (showNotes)
            {
                ImGui.TextWrapped("Notes:");
                ImGui.TextWrapped("- Estimates for aerobraking encounters depend on the slider selected or live orbit with periapsis and the vehicle's current mass.  Leaving your vehicle RCS on while timewarping to the encounter could dramatically change the estimate / outcome.");
                ImGui.TextWrapped("- Vehicle stability holding it's direction during the encounter can significantly affect aerobraking result.  Heavy RCS use because a vehicle is aerodynamically unstable can dramatically affect the real outcome.");
                ImGui.TextWrapped("- Best results vs estimates typically occur when the vehicle naturally has aerodynamic stability with minimal attitude oscillations.");
                ImGui.TextWrapped("- Slider entry mode assumes the vehicle soon performs a burn to achieve the periapsis height set by the slider.");
                ImGui.TextWrapped("- Be sure to estimate using the axis direction that the vehicle will be pointing velocity-forward during the encounter. :)");
                ImGui.NewLine();
            }


            ForceRealtimeForUnreachableSliderEstimate(vessel, vessel.GetBarometricAltitude());
            bool sliderUnavailable = forcedRealtimeEncounter is not null;
            if (!sliderUnavailable)
            {
                DrawToggleButton("Slider entry##AerobrakeTrialMode", !aerobrakeUseOrbitPeriapsis,
                    SwitchToSliderEntry);
                ImGui.SameLine();
            }
            DrawToggleButton("Realtime (orbit periapsis)##AerobrakeRealtimeMode", aerobrakeUseOrbitPeriapsis,
                () => aerobrakeUseOrbitPeriapsis = true);
            if (sliderUnavailable)
            {
                ImGui.SameLine();
                ImGui.TextColored(in ConsoleStyle.Danger, "Slider entry unavailable");
            }
            //ImGui.Text(aerobrakeUseOrbitPeriapsis ? "Using each encounter's live orbit/flight-plan periapsis:" : "Select an aerobrake periapsis height:");
            float heightSliderMaxKm = GetAerobrakeHeightSliderMaxKm();
            if (!aerobrakeUseOrbitPeriapsis)
                aerobrakePeriapsisHeightKm = Math.Clamp(aerobrakePeriapsisHeightKm, AerobrakeHeightSliderMinKm, heightSliderMaxKm);
            ImGui.BeginDisabled(aerobrakeUseOrbitPeriapsis);
            ImGui.SliderFloat(
                "Aerobrake periapsis height (km)##AerobrakePeriapsisHeight",
                ref aerobrakePeriapsisHeightKm,
                AerobrakeHeightSliderMinKm,
                heightSliderMaxKm,
                "%.1f");
            ImGui.EndDisabled();
            //ImGui.TextWrapped(aerobrakeUseOrbitPeriapsis
            //    ? "Realtime uses the current orbit/plan without a hypothetical periapsis change. It still models a full pass from atmospheric entry."
            //    : "Slider estimates assume the vehicle burns now, from its current position, to leave periapsis at the slider height. Only the body it is orbiting now is estimated.");
            ImGui.NewLine();
            DrawToggleButton("Freeze estimate during encounter##AerobrakeFreezeToggle", aerobrakeFreezeDuringEncounter,
                () => aerobrakeFreezeDuringEncounter = !aerobrakeFreezeDuringEncounter);
            if (ImGui.IsItemHovered())
            {
                ImGui.BeginTooltip();
                ImGui.Text("On: Encounter estimate values freeze during the encounter. Off: they update every frame.");
                ImGui.EndTooltip();
            }
            DrawToggleButton("Less accurate##AerobrakeAccuracy", !aerobrakeMoreAccurate, () => aerobrakeMoreAccurate = false);
            if (ImGui.IsItemHovered())
            {
                ImGui.BeginTooltip();
                ImGui.Text("Less accurate uses less grid/step sizes for a faster calculation.");
                ImGui.EndTooltip();
            };
            ImGui.SameLine();

            DrawToggleButton("More accurate##AerobrakeAccuracy", aerobrakeMoreAccurate, () => aerobrakeMoreAccurate = true);
            if (ImGui.IsItemHovered())
            {
                ImGui.BeginTooltip();
                ImGui.Text("More accurate mode uses more grid/step sizes for a slower, more precise calculation.");
                ImGui.EndTooltip();
            };

            DrawToggleButton("Estimate RCS use##AerobrakeRcsUse", aerobrakeEstimateRcsUse,
                () => aerobrakeEstimateRcsUse = !aerobrakeEstimateRcsUse);

            if (ImGui.IsItemHovered())
            {
                ImGui.BeginTooltip();
                ImGui.Text("Estimates fuel/mass loss, asssumes holding an OVEL Prograde/Retrograde attitude.");
                ImGui.EndTooltip();
            };

            if (aerobrakeEstimateRcsUse)
            {
                ImGui.SameLine();
                ImGui.SetNextItemWidth(180);
                ImGui.Combo("RCS use level##AerobrakeRcsUseLevel", ref aerobrakeRcsUseLevelIndex, AerobrakeRcsUseLevelNames, AerobrakeRcsUseLevelNames.Length);
            }

            if (aerobrakeEstimateRcsUse)
            {
                ImGui.Text($"      Assumed RCS consumption {vessel.Props.TotalMass * GetAerobrakeRcsMassFractionPerSecond():N3} kg/s, limited to available propellant.");
            }
            ImGui.Separator();
            ImGui.Text("Celestial Encounters:");
            ImGui.NewLine();

            if (selectedVesselEncounters.Count == 0)
            {
                ImGui.Text("   None predicted");
                return;
            }

            UniverseTime now = Universe.GetElapsedTime();
            for (int encounterIndex = 0; encounterIndex < selectedVesselEncounters.Count; encounterIndex++)
            {
                CelestialEncounter encounter = selectedVesselEncounters[encounterIndex];
                string label = GetBodyDisplayName(encounter.Celestial);
                if (encounter.IsCurrentBody) label += " (current orbit)";
                if (encounter.IsEstimate) label += " (estimate)";
                ImGui.Text("   " + label);

                ImGui.Text("      Time to closest: " + FormatDuration((encounter.ClosestApproachTime - now).Seconds()));
                if (encounter.ClosestAltitude > 0)
                    ImGui.Text($"      Closest approach: {encounter.ClosestAltitude / 1000.0:N1} km");
                if (encounter.ClosestAltitude <= 0)
                    ImGui.TextColored(in ConsoleStyle.Danger, "      Closest approach: Impact");


                ImGui.Text($"      Speed at closest: {encounter.SpeedAtClosestApproach:N1} m/s");
                // Specific energy above zero is hyperbolic; that excess is what must be shed to become captured.
                ImGui.Text(encounter.SpecificOrbitalEnergy > 0
                    ? $"      Orbital energy in excess of escape energy: {encounter.SpecificOrbitalEnergy / 1e6:N2} MJ/kg"
                    : "      Vehicle in orbit");
                ImGui.Text($"      Current orbital energy: {encounter.SpecificOrbitalEnergy / 1e6:N3} MJ/kg");
                if (ImGui.IsItemHovered())
                {
                    ImGui.SetTooltip("Negative values = bound orbit (parabolic), positive = unbound orbit (hyperbolic)");
                }
                ImGui.NewLine();

                if (IsSameEncounter(forcedRealtimeEncounter, encounter))
                {
                    ImGui.TextColored(in ConsoleStyle.Danger, "      No immediate burn from the vehicle's current position reaches the selected periapsis for this body");
                    ImGui.TextColored(in ConsoleStyle.Danger, "      Realtime mode is forced for this encounter because of this.");
                    ImGui.NewLine();
                }

                PhysicalAtmosphere? atmosphere = encounter.Celestial.GetPhysicalAtmosphere();
                double mass = vessel.Props.TotalMass;
                if (atmosphere == null || !(mass > 0)) continue;

                double periapsisAltitude = GetAerobrakePeriapsisAltitude(encounter);
                if (!TryGetEstimateAngularMomentum(atmosphere, encounter, periapsisAltitude, out _, out _))
                {
                    ImGui.TextColored(in ConsoleStyle.Danger, "      No immediate burn from the vehicle's current position reaches the selected periapsis for this body");
                    ImGui.NewLine();
                    continue;
                }

                // Air co-rotates with the body. The older air-at-rest setting is kept for reference:
                // double atmosphereSpinRate = includeSkin ? encounter.AtmosphereSpinRate : 0.0;
                RefinedAerobrakeEstimate? refined = GetDisplayedAerobrakeEstimate(vessel, encounterIndex, encounter, atmosphere, periapsisAltitude, mass);
                if (!refined.HasValue) continue;

                RememberAerobrakePrediction(vessel, encounter, refined.Value);
                DrawRefinedAerobrakeEstimate(refined.Value, encounterIndex, encounter, atmosphere);
                ImGui.NewLine();

                string chartId = $"##EncounterAtmosphereChart{encounterIndex}";
                DrawEncounterAtmosphereChart(chartId, encounter, periapsisAltitude, refined.Value.Inputs, refined.Value.Axes);
                ImGui.Checkbox(new ImString($"Show periapsis Cd{chartId}"), ref showPeriapsisCdCurves);
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Drag coefficient at periapsis at predicted speed");
                ImGui.SameLine();
                ImGui.Checkbox(new ImString($"Show max q and impact lines{chartId}"), ref showMaxQLine);
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Max dynamic pressure before vehicle failure and impact lines");
                ImGui.SameLine();
                ImGui.Checkbox(new ImString($"Tall Chart{chartId}"), ref showTallEncounterChart);
                ImGui.NewLine();

                DrawEncounterOrbitDiagram($"##EncounterOrbitDiagram{encounterIndex}", refined.Value);
            }
        }

        // Body-frame unit vector of a selected drag axis, pointing along the vehicle's velocity for that drag direction.
        internal static double3 GetAerobrakeAxisVector(int axisIndex, int direction) => axisIndex switch
        {
            0 => new double3(direction, 0, 0),
            1 => new double3(0, direction, 0),
            _ => new double3(0, 0, direction),
        };

        // The vehicle's aero surface mesh, or null when it has no faces to simulate.
        private static AeroSurface? GetVehicleAeroSurface(Vehicle vessel)
        {
            AeroSurface? surface = vessel.Parts.Aerodynamics?.Mesh.Surface;
            return surface is { FaceCount: > 0 } ? surface : null;
        }

        // Samples the game's surface-flow loads on one axis. Air flows opposite the velocity, so the air direction is the negated axis vector.
        private static AerobrakeSurfaceDragTable BuildSurfaceDragTable(AeroSurface surface, PhysicalAtmosphere atmosphere, double3 velocityDirection, AerobrakeGrid grid)
        {
            AeroSurfaceFlow flow = new AeroSurfaceFlow(surface, new BufferPool());
            System.Numerics.Vector3 airDirection = (-velocityDirection).ToBepu();
            flow.Update(airDirection);

            AtmosphericMixture mixture = atmosphere.Mixture;
            double top = atmosphere.Height;
            int altitudeCount = grid.AltitudeCount;
            int speedCount = grid.SpeedCount;
            double[,] cdA = new double[altitudeCount, speedCount];
            for (int a = 0; a < altitudeCount; a++)
            {
                double altitude = ClampToAtmosphere(atmosphere, top * a / (altitudeCount - 1));
                double temperature = atmosphere.ComputeTemperatureAtAltitude(altitude);
                double density = atmosphere.ComputeDensityAtAltitude(altitude);
                double speedOfSound = mixture.ComputeSpeedOfSound(temperature);
                float gamma = (float)mixture.ComputeGamma(temperature);
                for (int s = 0; s < speedCount; s++)
                {
                    double speed = AerobrakeTableMinSpeed * Math.Pow(AerobrakeTableMaxSpeed / AerobrakeTableMinSpeed, (double)s / (speedCount - 1));
                    LocalInclinationLaw law = new LocalInclinationLaw((float)(speed / speedOfSound), gamma);
                    SkinFrictionLaw friction = new SkinFrictionLaw(mixture, temperature, density, speed, null);
                    var loads = law.ComputeLoads(flow, in friction, airDirection, System.Numerics.Vector3.Zero, System.Numerics.Vector3.Zero);
                    cdA[a, s] = Math.Max(0.0, System.Numerics.Vector3.Dot(loads.ForcePerDynamicPressure, airDirection));
                }
            }
            return new AerobrakeSurfaceDragTable(cdA, top);
        }

        // Returns the cached surface table for this celestial, axis, and grid, building it on a miss.
        private static AerobrakeSurfaceDragTable GetSurfaceDragTable(AeroSurface surface, PhysicalAtmosphere atmosphere, int axisIndex, int direction, AerobrakeGrid grid)
        {
            if (!ReferenceEquals(surface, surfaceDragTableSource))
            {
                surfaceDragTables.Clear();
                surfaceDragTableSource = surface;
            }

            var key = (atmosphere, axisIndex, direction, grid);
            if (!surfaceDragTables.TryGetValue(key, out AerobrakeSurfaceDragTable? table))
            {
                table = BuildSurfaceDragTable(surface, atmosphere, GetAerobrakeAxisVector(axisIndex, direction), grid);
                surfaceDragTables[key] = table;
            }
            return table;
        }

        // Mesh area (m²) projected onto the air-flow direction. A solid panel counts when its outward normal faces the air;
        // a sheet counts on either face, so its |n·air| share is always exposed.
        private static double ComputeProjectedArea(AeroSurface surface, double3 bodyAxis)
        {
            System.Numerics.Vector3 airDirection = (-bodyAxis).ToBepu();
            BepuUtilities.Vector3Wide.Broadcast(airDirection, out var air);
            double area = 0;

            ref readonly AeroPanelGeometry solids = ref surface.Solids;
            for (int i = 0; i < solids.Normals.Length; i++)
            {
                BepuUtilities.Vector3Wide.Dot(in solids.Normals[i], in air, out var facing);
                area += SumLanes(solids, i, -facing);
            }

            ref readonly AeroPanelGeometry sheets = ref surface.Sheets;
            for (int i = 0; i < sheets.Normals.Length; i++)
            {
                BepuUtilities.Vector3Wide.Dot(in sheets.Normals[i], in air, out var facing);
                area += SumLanes(sheets, i, System.Numerics.Vector.Abs(facing));
            }
            return area;

            // Adds the areas of the panels in block i whose exposure is positive, ignoring padded lanes past the panel count.
            static double SumLanes(AeroPanelGeometry panels, int block, System.Numerics.Vector<float> exposure)
            {
                double sum = 0;
                var areas = panels.Areas[block];
                for (int lane = 0; lane < System.Numerics.Vector<float>.Count; lane++)
                {
                    int panel = block * System.Numerics.Vector<float>.Count + lane;
                    if (panel < panels.Count && exposure[lane] > 0)
                        sum += exposure[lane] * areas[lane];
                }
                return sum;
            }
        }

        // CdA / mass (m²/kg) for each selected axis; unselected axes are left out of the simulation.
        // The game's surface-flow model is used whenever the vehicle has an aero mesh. Without a mesh, the directional CdA is used, plus
        // the game's skin-friction term (0.1 × total surface area).
        private static AerobrakeAxisInput[] BuildAerobrakeAxisInputs(Vehicle vessel, PhysicalAtmosphere atmosphere, double mass, AerobrakeGrid grid)
        {
            AeroSurface? surface = GetVehicleAeroSurface(vessel);
            AerobrakeAxisInput[] inputs = new AerobrakeAxisInput[aerobrakeAxisDirections.Length];
            for (int i = 0; i < inputs.Length; i++)
            {
                int direction = aerobrakeAxisDirections[i];
                if (direction == 0)
                {
                    inputs[i] = new AerobrakeAxisInput(false, double.NaN, double.NaN, null);
                    continue;
                }

                AerobrakeAxisInput input;
                if (surface != null)
                    input = new AerobrakeAxisInput(true, double.NaN, mass, GetSurfaceDragTable(surface, atmosphere, i, direction, grid));
                else
                {
                    double cdA = vessel.Props.AerodynamicCdABody.ComputeCdA(GetAerobrakeAxisVector(i, direction));
                    cdA += 0.1 * vessel.Props.TotalSurfaceArea;
                    input = new AerobrakeAxisInput(true, cdA / mass, mass, null);
                }
                inputs[i] = input with
                {
                    EstimateRcsUse = aerobrakeEstimateRcsUse,
                    RcsPropellantMass = aerobrakeEstimateRcsUse ? Math.Clamp(vessel.PropellantMass, 0, mass) : 0,
                    RcsMassFractionPerSecond = GetAerobrakeRcsMassFractionPerSecond(),
                    RcsUseLevelName = aerobrakeEstimateRcsUse ? AerobrakeRcsUseLevelNames[aerobrakeRcsUseLevelIndex] : "None",
                    ProjectedArea = surface != null ? ComputeProjectedArea(surface, GetAerobrakeAxisVector(i, direction)) : 0
                };
            }
            return inputs;
        }

        private const int EncounterChartSampleCount = 200;
        private static readonly double[] encounterChartDensities = new double[EncounterChartSampleCount];
        private static readonly double[] encounterChartDynamicPressures = new double[EncounterChartSampleCount];

        // Inputs that the chart's q curve depends on. Orbit values are compared with a tiny tolerance because they are recomputed each frame.
        private readonly record struct EncounterChartKey(Celestial Celestial, PhysicalAtmosphere Atmosphere, bool UsesOrbitPeriapsis, double SpecificOrbitalEnergy, double ClosestDistance, double SpeedAtClosestApproach, ImmediateBurnState Burn);

        private static readonly Dictionary<string, (EncounterChartKey Key, double[] Pressures, double[] Speeds)> encounterChartCurves = new Dictionary<string, (EncounterChartKey Key, double[] Pressures, double[] Speeds)>();

        // Impact boundary per selected axis: the highest periapsis height whose simulated pass hits the surface. Lower periapsis means more drag,
        // so impacting heights sit below the boundary and the bisection relies on that ordering.
        private const int ImpactBoundarySearchIterations = 24;

        // Everything the impact search reads, copied on the UI thread so the worker never touches live game or UI state.
        private readonly record struct ImpactSearchState(CelestialEncounter Encounter, PhysicalAtmosphere Atmosphere, FrozenEncounterEstimate? Frozen, bool UseOrbitPeriapsis, ImmediateBurnState Burn, AerobrakeGrid Grid);

        private static bool PassImpactsAtPeriapsis(ImpactSearchState state, double periapsisAltitude, AerobrakeAxisInput input)
        {
            if (!TryGetEstimateAngularMomentum(state.Atmosphere, state.Encounter, periapsisAltitude, state.Frozen, state.UseOrbitPeriapsis, state.Burn, out double angularMomentum, out _)) return false;
            double mu = ((IParentBody)state.Encounter.Celestial).Mu;
            double radius = state.Encounter.Celestial.MeanRadius;
            return SimulateAerobrakePass(state.Atmosphere, mu, radius, angularMomentum, periapsisAltitude, input, state.Encounter.AtmosphereSpinRate, AerobrakePhysicsStepSeconds, state.Grid.StepFractionOfHeight).Impacted;
        }

        // Returns NaN when a periapsis at the surface does not impact, meaning the axis has no impact line.
        private static double ComputeImpactBoundaryAltitude(ImpactSearchState state, AerobrakeAxisInput input)
        {
            if (!PassImpactsAtPeriapsis(state, 0.0, input)) return double.NaN;
            double impacting = 0.0, exiting = state.Atmosphere.Height;
            for (int i = 0; i < ImpactBoundarySearchIterations; i++)
            {
                double middle = 0.5 * (impacting + exiting);
                if (PassImpactsAtPeriapsis(state, middle, input)) impacting = middle;
                else exiting = middle;
            }
            return impacting;
        }

        // What a boundary result was computed for. Equal requests mean the cached boundaries are still valid.
        private readonly record struct ImpactBoundaryRequest(EncounterChartKey Key, AerobrakeAxisInput[] Inputs, bool[] Selected, AerobrakeGrid Grid, double AtmosphereSpinRate, double PhysicsStepSeconds);

        private readonly record struct ImpactBoundaryResult(ImpactBoundaryRequest Request, double[] Boundaries);

        private readonly record struct ImpactBoundaryJob(ImpactBoundaryRequest Request, System.Threading.Tasks.Task<double[]> Task);

        private static readonly Dictionary<string, ImpactBoundaryResult> impactBoundaryResults = new Dictionary<string, ImpactBoundaryResult>();
        private static readonly Dictionary<string, ImpactBoundaryJob> impactBoundaryJobs = new Dictionary<string, ImpactBoundaryJob>();

        // Start at most one new search every this many seconds. Lines stay at their last result while a search runs.
        private const double ImpactBoundarySearchIntervalSeconds = 0.5;
        private static long impactBoundaryNextStartTimestamp;

        private static bool SameImpactBoundaryRequest(ImpactBoundaryRequest a, ImpactBoundaryRequest b) =>
            SameEncounterChartKey(a.Key, b.Key)
            && a.Grid == b.Grid
            && a.AtmosphereSpinRate == b.AtmosphereSpinRate
            && a.PhysicsStepSeconds == b.PhysicsStepSeconds
            && a.Inputs.AsSpan().SequenceEqual(b.Inputs)
            && a.Selected.AsSpan().SequenceEqual(b.Selected);

        // Impact boundary height (m) per axis, NaN where the axis is unselected or never impacts. Returns null until the first result exists.
        // Searches run on a worker thread from a snapshot taken here; completed results are only stored on the UI thread.
        private static double[]? GetImpactBoundaries(string canvasId, EncounterChartKey key, CelestialEncounter encounter, PhysicalAtmosphere atmosphere, AerobrakeAxisInput[] inputs, RefinedAerobrakeAxis[] axes)
        {
            bool[] selected = new bool[axes.Length];
            for (int a = 0; a < axes.Length; a++) selected[a] = axes[a].Selected && a < inputs.Length;
            ImpactBoundaryRequest request = new ImpactBoundaryRequest(key, (AerobrakeAxisInput[])inputs.Clone(), selected, GetAerobrakeGrid(), encounter.AtmosphereSpinRate, AerobrakePhysicsStepSeconds);

            if (impactBoundaryJobs.TryGetValue(canvasId, out ImpactBoundaryJob job) && job.Task.IsCompleted)
            {
                impactBoundaryJobs.Remove(canvasId);
                if (job.Task.Status == System.Threading.Tasks.TaskStatus.RanToCompletion)
                    impactBoundaryResults[canvasId] = new ImpactBoundaryResult(job.Request, job.Task.Result);
            }

            bool hasResult = impactBoundaryResults.TryGetValue(canvasId, out ImpactBoundaryResult cached);
            if (hasResult && SameImpactBoundaryRequest(cached.Request, request)) return cached.Boundaries;

            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (!impactBoundaryJobs.ContainsKey(canvasId) && now >= impactBoundaryNextStartTimestamp)
            {
                ImpactSearchState state = new ImpactSearchState(encounter, atmosphere, frozenEncounterEstimate, aerobrakeUseOrbitPeriapsis, immediateBurnState, request.Grid);
                impactBoundaryJobs[canvasId] = new ImpactBoundaryJob(request, System.Threading.Tasks.Task.Run(() => ComputeImpactBoundaries(state, request)));
                impactBoundaryNextStartTimestamp = now + (long)(ImpactBoundarySearchIntervalSeconds * System.Diagnostics.Stopwatch.Frequency);
            }

            return hasResult ? cached.Boundaries : null;
        }

        private static double[] ComputeImpactBoundaries(ImpactSearchState state, ImpactBoundaryRequest request)
        {
            double[] boundaries = new double[request.Selected.Length];
            for (int a = 0; a < boundaries.Length; a++)
                boundaries[a] = request.Selected[a] ? ComputeImpactBoundaryAltitude(state, request.Inputs[a]) : double.NaN;
            return boundaries;
        }

        // Chart overlays, both hidden by default. The periapsis Cd curves use the mesh projected area, so they need an aero mesh.
        private static bool showPeriapsisCdCurves;
        private static bool showMaxQLine;
        private static bool showTallEncounterChart;
        private static readonly ImColor8[] periapsisCdColors = { new ImColor8(90, 230, 220, 255), new ImColor8(170, 230, 90, 255), new ImColor8(190, 150, 255, 255) };
        private static readonly ImColor8 maxQColor = new ImColor8(255, 60, 60, 255);

        private static bool SameEncounterChartKey(EncounterChartKey a, EncounterChartKey b) =>
            ReferenceEquals(a.Celestial, b.Celestial)
            && ReferenceEquals(a.Atmosphere, b.Atmosphere)
            && a.UsesOrbitPeriapsis == b.UsesOrbitPeriapsis
            && Math.Abs(a.SpecificOrbitalEnergy - b.SpecificOrbitalEnergy) <= 1e-9 * Math.Max(1.0, Math.Abs(a.SpecificOrbitalEnergy))
            && Math.Abs(a.ClosestDistance - b.ClosestDistance) <= 1e-9 * Math.Max(1.0, Math.Abs(a.ClosestDistance))
            && Math.Abs(a.SpeedAtClosestApproach - b.SpeedAtClosestApproach) <= 1e-9 * Math.Max(1.0, Math.Abs(a.SpeedAtClosestApproach))
            && ReferenceEquals(a.Burn.Parent, b.Burn.Parent)
            && Math.Abs(a.Burn.Radius - b.Burn.Radius) <= 1e-4 * Math.Max(1.0, Math.Abs(a.Burn.Radius))
            && Math.Abs(a.Burn.RadialSpeed - b.Burn.RadialSpeed) <= 1e-4 * Math.Max(1.0, Math.Abs(a.Burn.RadialSpeed))
            && Math.Abs(a.Burn.AngularMomentum - b.Burn.AngularMomentum) <= 1e-4 * Math.Max(1.0, Math.Abs(a.Burn.AngularMomentum));

        // Density and q vs periapsis altitude, both on log10 vertical axes (density left, q right) since each spans many decades.
        // Axis labels show the value as a plain decimal (e.g. 0.01, 1.00) rather than scientific notation.
        private static string FormatDecadeLabel(int decade) => Math.Pow(10, decade).ToString("F3");

        private static void DrawEncounterAtmosphereChart(string canvasId, CelestialEncounter encounter, double periapsisAltitude, AerobrakeAxisInput[] inputs, RefinedAerobrakeAxis[] axes)
        {
            PhysicalAtmosphere? atmosphere = encounter.Celestial.GetPhysicalAtmosphere();
            if (atmosphere == null) return;

            double top = atmosphere.Height;
            if (!(top > 0)) return;

            double radius = encounter.Celestial.MeanRadius;

            // The q curve solves a course change at every sample in slider mode, so it is reused while the encounter's orbit and atmosphere are unchanged.
            var key = new EncounterChartKey(encounter.Celestial, atmosphere, aerobrakeUseOrbitPeriapsis, encounter.SpecificOrbitalEnergy, encounter.ClosestDistance, encounter.SpeedAtClosestApproach,
                aerobrakeUseOrbitPeriapsis ? default : immediateBurnState);
            if (!encounterChartCurves.TryGetValue(canvasId, out var cachedCurve) || !SameEncounterChartKey(cachedCurve.Key, key))
            {
                double[] curve = new double[EncounterChartSampleCount];
                double[] speeds = new double[EncounterChartSampleCount];
                for (int i = 0; i < EncounterChartSampleCount; i++)
                {
                    double altitude = top * i / (EncounterChartSampleCount - 1);
                    // Periapsis speed and q for the reshaped orbit at this height; NaN speed where that periapsis cannot exist.
                    (double speed, double periapsisQ) = ComputePeriapsisState(atmosphere, encounter, altitude);
                    speeds[i] = speed;
                    curve[i] = double.IsNaN(periapsisQ) ? 0.0 : periapsisQ;
                }
                cachedCurve = (key, curve, speeds);
                encounterChartCurves[canvasId] = cachedCurve;
            }
            Array.Copy(cachedCurve.Pressures, encounterChartDynamicPressures, EncounterChartSampleCount);

            double maxPeriapsisQ = 0.0;
            for (int i = 0; i < EncounterChartSampleCount; i++)
            {
                double altitude = top * i / (EncounterChartSampleCount - 1);
                encounterChartDensities[i] = atmosphere.ComputeDensityAtAltitude(ClampToAtmosphere(atmosphere, altitude));
                maxPeriapsisQ = Math.Max(maxPeriapsisQ, encounterChartDynamicPressures[i]);
            }

            // Same unit rule as the predicted peak q line: Pa below 5000, kPa otherwise, judged on the largest q shown (the max-q line only when it is shown).
            double largestQ = showMaxQLine ? Math.Max(maxPeriapsisQ, AerobrakeMaxDynamicPressure) : maxPeriapsisQ;
            bool qInKilopascals = largestQ >= 5000.0;
            double unitScale = qInKilopascals ? 1000.0 : 1.0;
            string qUnit = qInKilopascals ? "kPa" : "Pa";
            for (int i = 0; i < EncounterChartSampleCount; i++)
                encounterChartDynamicPressures[i] /= unitScale;

            // Periapsis Cd per selected axis: CdA at the periapsis speed divided by the mesh area projected on that axis.
            // Points with no periapsis (NaN speed) are skipped. Axes without a mesh have no projected area, so they are skipped too.
            var cdCurves = new List<(int Axis, double[] Values)>();
            double maxCd = 0.0;
            if (showPeriapsisCdCurves)
            {
                for (int a = 0; a < inputs.Length && a < axes.Length; a++)
                {
                    AerobrakeAxisInput input = inputs[a];
                    if (!axes[a].Selected || !(input.ProjectedArea > 0)) continue;

                    double[] values = new double[EncounterChartSampleCount];
                    for (int i = 0; i < EncounterChartSampleCount; i++)
                    {
                        double speed = cachedCurve.Speeds[i];
                        double altitude = top * i / (EncounterChartSampleCount - 1);
                        values[i] = double.IsNaN(speed) ? double.NaN : input.CdAOverMassAt(altitude, speed) * input.Mass / input.ProjectedArea;
                        if (!double.IsNaN(values[i])) maxCd = Math.Max(maxCd, values[i]);
                    }
                    cdCurves.Add((a, values));
                }
            }

            // Impact boundary per selected axis, only computed while the max-q overlay (which holds the impact lines) is shown.
            double[]? impactBoundaries = showMaxQLine ? GetImpactBoundaries(canvasId, key, encounter, atmosphere, inputs, axes) : null;

            // Cd axis runs from 0 to a whole multiple of its tick step, so tick labels stay on round numbers.
            double cdStep = maxCd <= 1.0 ? 0.25 : maxCd <= 3.0 ? 0.5 : 1.0;
            double cdTop = Math.Max(cdStep, Math.Ceiling(maxCd / cdStep) * cdStep);

            GetLogDecadeRange(encounterChartDensities, double.NaN, out int densityLow, out int densityHigh);
            GetLogDecadeRange(encounterChartDynamicPressures, showMaxQLine ? AerobrakeMaxDynamicPressure / unitScale : double.NaN, out int qLow, out int qHigh);

            float2 canvasPosition = ImGui.GetCursorScreenPos();
            float2 canvasSize = new float2(ImGui.GetContentRegionAvail().X, showTallEncounterChart ? 600f : 300f);
            int densityStep = Math.Max(1, (int)Math.Ceiling((densityHigh - densityLow) / 6.0));
            int qStep = Math.Max(1, (int)Math.Ceiling((qHigh - qLow) / 6.0));

            // Size each side margin to its widest axis label, with at least ~12% of the canvas width per side.
            float widestDensityLabel = 0f;
            for (int decade = densityLow; decade <= densityHigh; decade += densityStep)
                widestDensityLabel = Math.Max(widestDensityLabel, ImGui.CalcTextSize(new ImString(FormatDecadeLabel(decade))).X);
            float widestQLabel = 0f;
            for (int decade = qLow; decade <= qHigh; decade += qStep)
                widestQLabel = Math.Max(widestQLabel, ImGui.CalcTextSize(new ImString(FormatDecadeLabel(decade))).X);
            // The Cd axis sits to the right of the q labels, so its column is reserved only when its curves are drawn.
            bool drawCdAxis = showPeriapsisCdCurves && cdCurves.Count > 0;
            float widestCdLabel = 0f;
            if (drawCdAxis)
                for (int tick = 0; tick <= (int)Math.Round(cdTop / cdStep); tick++)
                    widestCdLabel = Math.Max(widestCdLabel, ImGui.CalcTextSize(new ImString((tick * cdStep).ToString("0.00"))).X);

            float minimumSideMargin = canvasSize.X * 0.12f;
            float leftMargin = Math.Max(minimumSideMargin, widestDensityLabel + 28f);
            float rightMargin = Math.Max(minimumSideMargin, widestQLabel + 28f);
            if (drawCdAxis)
                rightMargin += widestCdLabel + 36f;
            float topMargin = ImGui.GetFontSize() + 16f;
            float bottomMargin = ImGui.GetFontSize() * 2f + 24f;
            float2 plotTopLeft = new float2(canvasPosition.X + leftMargin, canvasPosition.Y + topMargin);
            float2 plotBottomRight = new float2(canvasPosition.X + canvasSize.X - rightMargin, canvasPosition.Y + canvasSize.Y - bottomMargin);
            float plotWidth = plotBottomRight.X - plotTopLeft.X;
            float plotHeight = plotBottomRight.Y - plotTopLeft.Y;
            if (plotWidth <= 10f || plotHeight <= 10f) return;

            ImGui.InvisibleButton(canvasId, canvasSize, ImGuiButtonFlags.None);
            var drawList = ImGui.GetWindowDrawList();
            var panelColor = new ImColor8(18, 28, 36, 255);
            var gridColor = new ImColor8(57, 78, 88, 255);
            var axisColor = new ImColor8(190, 210, 220, 255);
            var labelColor = new ImColor8(210, 220, 226, 255);
            var densityColor = new ImColor8(102, 180, 255, 255);
            var qColor = new ImColor8(255, 120, 200, 255);
            var selectionColor = new ImColor8(255, 202, 92, 255);
            var cdAxisColor = new ImColor8(160, 240, 200, 255);

            drawList.AddRectFilled(canvasPosition, new float2(canvasPosition.X + canvasSize.X, canvasPosition.Y + canvasSize.Y), panelColor, 0f, ImDrawFlags.None);

            float XAt(double altitude) => plotTopLeft.X + plotWidth * (float)Math.Clamp(altitude / top, 0.0, 1.0);
            float YAt(double value, int lowDecade, int highDecade)
            {
                if (!(value > 0)) return plotBottomRight.Y;
                double fraction = (Math.Log10(value) - lowDecade) / (highDecade - lowDecade);
                return plotBottomRight.Y - plotHeight * (float)Math.Clamp(fraction, 0.0, 1.0);
            }

            // Altitude grid and labels
            const int heightTickCount = 5;
            for (int tick = 0; tick <= heightTickCount; tick++)
            {
                float fraction = tick / (float)heightTickCount;
                float x = plotTopLeft.X + plotWidth * fraction;
                drawList.AddLine(new float2(x, plotTopLeft.Y), new float2(x, plotBottomRight.Y), gridColor, 1f);
                drawList.AddText(new float2(x - 12f, plotBottomRight.Y + 8f), labelColor, new ImString((top / 1000.0 * fraction).ToString("N1")));
            }

            // Density decades: grid lines with labels on the left
            for (int decade = densityLow; decade <= densityHigh; decade += densityStep)
            {
                float y = YAt(Math.Pow(10, decade), densityLow, densityHigh);
                drawList.AddLine(new float2(plotTopLeft.X, y), new float2(plotBottomRight.X, y), gridColor, 1f);
                ImString text = new ImString(FormatDecadeLabel(decade));
                float width = ImGui.CalcTextSize(text).X;
                drawList.AddText(new float2(plotTopLeft.X - width - 8f, y - ImGui.GetFontSize() * 0.5f), densityColor, text);
            }

            // q decades: tick marks with labels on the right
            for (int decade = qLow; decade <= qHigh; decade += qStep)
            {
                float y = YAt(Math.Pow(10, decade), qLow, qHigh);
                drawList.AddLine(new float2(plotBottomRight.X, y), new float2(plotBottomRight.X + 6f, y), qColor, 2f);
                drawList.AddText(new float2(plotBottomRight.X + 10f, y - ImGui.GetFontSize() * 0.5f), qColor, new ImString(FormatDecadeLabel(decade)));
            }

            // Cd axis: linear ticks in the column right of the q labels.
            float cdAxisX = plotBottomRight.X + widestQLabel + 30f;
            float YAtCd(double cd) => plotBottomRight.Y - plotHeight * (float)Math.Clamp(cd / cdTop, 0.0, 1.0);
            if (drawCdAxis)
            {
                drawList.AddLine(new float2(cdAxisX, plotTopLeft.Y), new float2(cdAxisX, plotBottomRight.Y), cdAxisColor, 2f);
                for (int tick = 0; tick <= (int)Math.Round(cdTop / cdStep); tick++)
                {
                    double cd = tick * cdStep;
                    float y = YAtCd(cd);
                    drawList.AddLine(new float2(cdAxisX, y), new float2(cdAxisX + 6f, y), cdAxisColor, 2f);
                    drawList.AddText(new float2(cdAxisX + 10f, y - ImGui.GetFontSize() * 0.5f), cdAxisColor, new ImString(cd.ToString("0.00")));
                }
            }

            drawList.AddLine(plotTopLeft, new float2(plotTopLeft.X, plotBottomRight.Y), axisColor, 2f);
            drawList.AddLine(plotBottomRight, new float2(plotBottomRight.X, plotTopLeft.Y), axisColor, 2f);
            drawList.AddLine(new float2(plotTopLeft.X, plotBottomRight.Y), plotBottomRight, axisColor, 2f);

            ImString heightTitle = new ImString("Periapsis height above surface (km)");
            drawList.AddText(new float2(plotTopLeft.X + (plotWidth - ImGui.CalcTextSize(heightTitle).X) * 0.5f, canvasPosition.Y + canvasSize.Y - ImGui.GetFontSize() - 6f), labelColor, heightTitle);
            drawList.AddText(new float2(canvasPosition.X + 6f, canvasPosition.Y + 4f), densityColor, new ImString("Density (kg/m³)"));
            ImString qTitle = new ImString($"q ({qUnit})");
            drawList.AddText(new float2(plotBottomRight.X + 10f, canvasPosition.Y + 4f), qColor, qTitle);
            if (drawCdAxis)
            {
                ImString cdTitle = new ImString("Cd");
                drawList.AddText(new float2(canvasPosition.X + canvasSize.X - ImGui.CalcTextSize(cdTitle).X - 6f, canvasPosition.Y + 4f), cdAxisColor, cdTitle);
            }

            // Max q: horizontal red line at the structural limit, in the same units as the q curve.
            if (showMaxQLine)
            {
                float maxQY = YAt(AerobrakeMaxDynamicPressure / unitScale, qLow, qHigh);
                drawList.AddLine(new float2(plotTopLeft.X, maxQY), new float2(plotBottomRight.X, maxQY), maxQColor, 2f);
                ImString maxQLabel = new ImString($"max q {AerobrakeMaxDynamicPressure / unitScale:0.##} {qUnit}");
                drawList.AddText(new float2(plotBottomRight.X - ImGui.CalcTextSize(maxQLabel).X - 6f, maxQY - ImGui.GetFontSize() - 2f), maxQColor, maxQLabel);
            }

            for (int i = 1; i < EncounterChartSampleCount; i++)
            {
                double previousAltitude = top * (i - 1) / (EncounterChartSampleCount - 1);
                double altitude = top * i / (EncounterChartSampleCount - 1);
                float previousX = XAt(previousAltitude);
                float x = XAt(altitude);
                drawList.AddLine(
                    new float2(previousX, YAt(encounterChartDensities[i - 1], densityLow, densityHigh)),
                    new float2(x, YAt(encounterChartDensities[i], densityLow, densityHigh)),
                    densityColor, 2f);
                drawList.AddLine(
                    new float2(previousX, YAt(encounterChartDynamicPressures[i - 1], qLow, qHigh)),
                    new float2(x, YAt(encounterChartDynamicPressures[i], qLow, qHigh)),
                    qColor, 2f);
            }

            // Periapsis Cd curves, one per selected axis. A NaN point breaks the line rather than drawing to zero.
            foreach (var (axisIndex, values) in cdCurves)
            {
                ImColor8 curveColor = periapsisCdColors[axisIndex % periapsisCdColors.Length];
                for (int i = 1; i < EncounterChartSampleCount; i++)
                {
                    if (double.IsNaN(values[i - 1]) || double.IsNaN(values[i])) continue;
                    drawList.AddLine(
                        new float2(XAt(top * (i - 1) / (EncounterChartSampleCount - 1)), YAtCd(values[i - 1])),
                        new float2(XAt(top * i / (EncounterChartSampleCount - 1)), YAtCd(values[i])),
                        curveColor, 2f);
                }
            }

            // Impact lines: red vertical line at each axis's impact boundary, labelled along the bottom. Axes that never impact get no line.
            if (impactBoundaries != null)
            {
                int impactRow = 0;
                for (int a = 0; a < impactBoundaries.Length; a++)
                {
                    if (double.IsNaN(impactBoundaries[a])) continue;
                    float impactX = XAt(impactBoundaries[a]);
                    drawList.AddLine(new float2(impactX, plotTopLeft.Y), new float2(impactX, plotBottomRight.Y), maxQColor, 2f);
                    ImString impactLabel = new ImString($"{axes[a].Label} impact or decaying orbit at or below {impactBoundaries[a] / 1000.0:N1} km");
                    drawList.AddText(new float2(impactX + 6f, plotBottomRight.Y - ImGui.GetFontSize() * (impactRow + 1) - 4f), maxQColor, impactLabel);
                    impactRow++;
                }
            }

            // Selected height: vertical line at the chosen periapsis altitude, with a marker on the q curve at the q that periapsis gives.
            float selectedX = XAt(periapsisAltitude);
            drawList.AddLine(new float2(selectedX, plotTopLeft.Y), new float2(selectedX, plotBottomRight.Y), selectionColor, 1.5f);
            (double selectedSpeed, double selectedQ) = ComputePeriapsisState(atmosphere, encounter, periapsisAltitude);
            if (!double.IsNaN(selectedQ) && periapsisAltitude < top)
            {
                float selectedY = YAt(selectedQ / unitScale, qLow, qHigh);
                drawList.AddCircleFilled(new float2(selectedX, selectedY), 5f, selectionColor);
                ImString selectedLabel = new ImString($"{periapsisAltitude / 1000.0:N1} km, q {selectedQ / unitScale:0.##} {qUnit}");
                drawList.AddText(new float2(selectedX + 6f, plotTopLeft.Y + 2f), selectionColor, selectedLabel);
            }

            // Cd markers at the selected height, one per curve, with the value listed under the selection label.
            if (drawCdAxis && !double.IsNaN(selectedSpeed) && periapsisAltitude < top)
            {
                int labelRow = 1;
                foreach (var (axisIndex, _) in cdCurves)
                {
                    AerobrakeAxisInput input = inputs[axisIndex];
                    double cdAtSelected = input.CdAOverMassAt(periapsisAltitude, selectedSpeed) * input.Mass / input.ProjectedArea;
                    if (double.IsNaN(cdAtSelected)) continue;
                    ImColor8 curveColor = periapsisCdColors[axisIndex % periapsisCdColors.Length];
                    drawList.AddCircleFilled(new float2(selectedX, YAtCd(cdAtSelected)), 4f, curveColor);
                    ImString cdLabel = new ImString($"{axes[axisIndex].Label} Cd {cdAtSelected:0.000}");
                    drawList.AddText(new float2(selectedX + 6f, plotTopLeft.Y + 2f + ImGui.GetFontSize() * labelRow), curveColor, cdLabel);
                    labelRow++;
                }
            }
        }

        // Current orbit (blue) and predicted post-encounter orbit (orange) around the celestial, periapsis of both drawn along +x.
        // The post-encounter orbit is taken from the first selected axis whose pass completed without impact.
        private static void DrawEncounterOrbitDiagram(string canvasId, RefinedAerobrakeEstimate estimate)
        {
            double mu = estimate.Mu;
            double radius = estimate.Radius;
            double radius_plus_atmosphere = radius + estimate.Atmosphere.Height;
            if (!(mu > 0) || !(radius > 0)) return;

            double preAngularMomentum = estimate.CurrentAngularMomentum;
            double preSemiLatus = preAngularMomentum * preAngularMomentum / mu;
            double preEccentricity = Math.Sqrt(Math.Max(0.0, 1.0 + 2.0 * estimate.SpecificOrbitalEnergy * preAngularMomentum * preAngularMomentum / (mu * mu)));

            bool hasPost = false;
            double postSemiLatus = double.NaN, postEccentricity = double.NaN;
            foreach (RefinedAerobrakeAxis axis in estimate.Axes)
            {
                if (!axis.Selected || !axis.Pass.Completed || axis.Pass.Impacted || double.IsNaN(axis.Pass.ExitSemiLatusRectum)) continue;
                hasPost = true;
                postSemiLatus = axis.Pass.ExitSemiLatusRectum;
                postEccentricity = axis.Pass.ExitEccentricity;
                break;
            }

            // Sample each conic as (x, y) points in body-centred coordinates, periapsis along +x.
            // Unbound arcs stop at 98% of their asymptote angle, the largest angle where the radius is finite.
            const int segments = 240;
            const double unboundFraction = 0.98;
            static List<(double X, double Y)> SampleConic(double semiLatus, double eccentricity)
            {
                double thetaLimit = eccentricity < 1 ? Math.PI : unboundFraction * Math.Acos(-1.0 / eccentricity);
                var points = new List<(double X, double Y)>(segments + 1);
                for (int i = 0; i <= segments; i++)
                {
                    double theta = -thetaLimit + 2.0 * thetaLimit * i / segments;
                    double r = semiLatus / (1.0 + eccentricity * Math.Cos(theta));
                    points.Add((r * Math.Cos(theta), r * Math.Sin(theta)));
                }
                return points;
            }

            var preArc = SampleConic(preSemiLatus, preEccentricity);
            var postArc = hasPost ? SampleConic(postSemiLatus, postEccentricity) : null;

            // Fit the bounding box of both arcs and the body circle into the canvas.
            double minX = -radius, maxX = radius, minY = -radius, maxY = radius;
            foreach (var arc in new[] { preArc, postArc })
            {
                if (arc == null) continue;
                foreach (var (x, y) in arc)
                {
                    minX = Math.Min(minX, x);
                    maxX = Math.Max(maxX, x);
                    minY = Math.Min(minY, y);
                    maxY = Math.Max(maxY, y);
                }
            }

            float2 canvasPosition = ImGui.GetCursorScreenPos();
            float2 canvasSize = new float2(ImGui.GetContentRegionAvail().X, 300f);
            ImGui.InvisibleButton(canvasId, canvasSize, ImGuiButtonFlags.None);
            var drawList = ImGui.GetWindowDrawList();
            var panelColor = new ImColor8(18, 28, 36, 255);
            var labelColor = new ImColor8(210, 220, 226, 255);
            var preColor = new ImColor8(102, 180, 255, 255);
            var postColor = new ImColor8(255, 170, 60, 255);
            var bodyColor = new ImColor8(120, 160, 120, 255);
            // grey with transparency for the shaded body plus atmosphere - grey would be ()
            var shadedBodyColor = new ImColor8(128, 128, 12, 128);
            drawList.AddRectFilled(canvasPosition, new float2(canvasPosition.X + canvasSize.X, canvasPosition.Y + canvasSize.Y), panelColor, 0f, ImDrawFlags.None);

            const float margin = 10f;
            double availableWidth = Math.Max(1.0, canvasSize.X - 2f * margin);
            double availableHeight = Math.Max(1.0, canvasSize.Y - 2f * margin);
            double boxWidth = maxX - minX;
            double boxHeight = maxY - minY;
            double scale = Math.Min(availableWidth / boxWidth, availableHeight / boxHeight);
            double offsetX = margin + (availableWidth - boxWidth * scale) * 0.5;
            double offsetY = margin + (availableHeight - boxHeight * scale) * 0.5;
            float2 ToScreen(double x, double y) => new float2(
                canvasPosition.X + (float)(offsetX + (x - minX) * scale),
                canvasPosition.Y + (float)(offsetY + (maxY - y) * scale));

            void DrawArc(List<(double X, double Y)> arc, ImColor8 color)
            {
                for (int i = 1; i < arc.Count; i++)
                    drawList.AddLine(ToScreen(arc[i - 1].X, arc[i - 1].Y), ToScreen(arc[i].X, arc[i].Y), color, 2f);
            }

            float2 bodyCenter = ToScreen(0, 0);
            // Draws first a shaded circle representing the body plus atmosphere.
            float bodyPixels_plus_atmosphere = (float)Math.Max(1.5, radius_plus_atmosphere * scale);
            drawList.AddCircleFilled(bodyCenter, bodyPixels_plus_atmosphere, shadedBodyColor);
            // Next draws the actual body as solid circle over the shaded atmosphere.
            float bodyPixels = (float)Math.Max(1.5, radius * scale);
            drawList.AddCircleFilled(bodyCenter, bodyPixels, bodyColor);

            // Draws the pre- and post-encounter arcs.
            if (postArc != null) DrawArc(postArc, postColor);
            DrawArc(preArc, preColor);

            if (estimate.Axes.Any(axis => axis.Selected && axis.Pass.Impacted))
            {
                float armPixels = Math.Max(6f, bodyPixels * 1.5f);
                var impactColor = new ImColor8(235, 45, 45, 255);
                drawList.AddLine(new float2(bodyCenter.X - armPixels, bodyCenter.Y - armPixels), new float2(bodyCenter.X + armPixels, bodyCenter.Y + armPixels), impactColor, 3f);
                drawList.AddLine(new float2(bodyCenter.X - armPixels, bodyCenter.Y + armPixels), new float2(bodyCenter.X + armPixels, bodyCenter.Y - armPixels), impactColor, 3f);
            }

            // Legend stuff: draws lines and labels for the current orbit and predicted after encounter.
            float fontHalf = ImGui.GetFontSize() * 0.5f;
            float lineHeight = ImGui.GetFontSize() + 6f;
            float2 legendStart = new float2(canvasPosition.X + 8f, canvasPosition.Y + 8f);
            drawList.AddLine(new float2(legendStart.X, legendStart.Y + fontHalf), new float2(legendStart.X + 22f, legendStart.Y + fontHalf), preColor, 2f);
            drawList.AddText(new float2(legendStart.X + 30f, legendStart.Y), labelColor, new ImString("Current orbit"));
            drawList.AddLine(new float2(legendStart.X, legendStart.Y + lineHeight + fontHalf), new float2(legendStart.X + 22f, legendStart.Y + lineHeight + fontHalf), postColor, 2f);
            drawList.AddText(new float2(legendStart.X + 30f, legendStart.Y + lineHeight), labelColor,
                new ImString(hasPost ? "Predicted after encounter" : "No completed predicted pass"));
        }

        // Whole log10 decades covering the positive values (and the optional extra value), capped at 12 decades.
        private static void GetLogDecadeRange(double[] values, double include, out int lowDecade, out int highDecade)
        {
            double minPositive = double.PositiveInfinity;
            double maxPositive = 0;
            foreach (double value in values)
            {
                if (value > 0)
                {
                    minPositive = Math.Min(minPositive, value);
                    maxPositive = Math.Max(maxPositive, value);
                }
            }
            if (include > 0)
            {
                minPositive = Math.Min(minPositive, include);
                maxPositive = Math.Max(maxPositive, include);
            }
            if (maxPositive <= 0)
            {
                lowDecade = -1;
                highDecade = 0;
                return;
            }

            highDecade = (int)Math.Ceiling(Math.Log10(maxPositive));
            lowDecade = Math.Max((int)Math.Floor(Math.Log10(minPositive)), highDecade - 12);
            if (lowDecade >= highDecade) lowDecade = highDecade - 1;
        }

        private static string FormatDuration(double seconds)
        {
            TimeSpan span = TimeSpan.FromSeconds(Math.Max(0, seconds));
            return span.TotalDays >= 1
                ? $"{(int)span.TotalDays}d {span.Hours:D2}:{span.Minutes:D2}:{span.Seconds:D2}"
                : $"{span.Hours:D2}:{span.Minutes:D2}:{span.Seconds:D2}";
        }
    }
}
