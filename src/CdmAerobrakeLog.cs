using Brutal.Numerics;
using KSA;
using StarMap.API;
using System.Globalization;
using System.Text;
using ImGui = Brutal.ImGuiApi.ImGui;

namespace Compendium
{
    public partial class Compendium
    {
        private const string AerobrakeLogFileName = "aerobrake-encounters-v7.csv";

        private readonly record struct AerobrakeDiagnostics(
            double3 AirVelocityBody, double3 InertialVelocityBody, double3 RadialDirectionBody,
            double3 MeasuredAccelerationBody, double3 NominalThrustBody,
            double3 EndpointThrustBody, double3 AverageThrustBody, double3 BodyRates,
            double Density, double ProfileDensity, double Temperature, double SpeedOfSound,
            double SimStepSeconds, double MeasurementSeconds, bool EnvironmentMatchesBody,
            double3 AverageRcsThrustBody, double3 AverageEngineThrustBody,
            double AveragePropellantFlow, double AverageRcsPropellantFlow, double AverageEnginePropellantFlow,
            bool IsOnRails)
        {
            public double AirSpeed => AirVelocityBody.Length();
            public double3 AirDirectionBody => AirVelocityBody.NormalizeOrZero();
            public double MeasuredPower => double3.Dot(MeasuredAccelerationBody, InertialVelocityBody);
            public double ThrustPower(double mass) => double3.Dot(AverageThrustBody, InertialVelocityBody) / mass;
            public double3 ResidualAcceleration(double mass) => MeasuredAccelerationBody - EndpointThrustBody / mass;
            public double OpposingAcceleration(double mass) => -double3.Dot(ResidualAcceleration(mass), AirDirectionBody);
        }

        private readonly record struct AerobrakeActualState(
            Celestial Body, double Time, double AtmosphereHeight, double Mu, double Radius,
            double3 Position, double3 Velocity, double Mass, double PropellantMass, int Parts,
            double SurfaceArea, double PeriapsisAltitude, double ApoapsisAltitude,
            double DynamicPressure, double MeasuredAcceleration, double Thrust)
        {
            public AerobrakeDiagnostics? Diagnostics { get; init; }
            public double Altitude => Position.Length() - Radius;
            public double Speed => Velocity.Length();
            public double Energy => 0.5 * Velocity.LengthSquared() - Mu / Position.Length();
            public double AngularMomentum => double3.Cross(Position, Velocity).Length();
            public double RadialSpeed => double3.Dot(Position, Velocity) / Position.Length();
            public bool Inside => Altitude < AtmosphereHeight;
            public double AtmosphereTopSpeed => Math.Sqrt(Math.Max(0, 2 * (Energy + Mu / (Radius + AtmosphereHeight))));
        }

        private sealed record AerobrakePrediction(
            CelestialEncounter Encounter, RefinedAerobrakeEstimate Estimate, double Time,
            double Mass, int Parts, double SurfaceArea, string DragModel);

        private sealed class AerobrakeObservedPass(AerobrakeActualState before, AerobrakePrediction prediction, double entryTime)
        {
            public AerobrakeActualState Before { get; } = before;
            public AerobrakePrediction Prediction { get; } = prediction;
            public double EntryTime { get; } = entryTime;
            public double ClosestAltitude = double.PositiveInfinity;
            public double ClosestSpeed;
            public double PeakDynamicPressure;
            public double PeakMeasuredAcceleration;
            public double PeakThrust;
            public double MaxSampleGap;
            public AerobrakeActualState? ClosestState;
            public AerobrakeActualState? PeakPressureState;
            public double ThrustWork;
            public double MeasuredWork;
            public double DiagnosticsCoverageSeconds;
            public double PeakAverageThrust;
            public double PeakEndpointThrust;
            public double RcsWork;
            public double EngineWork;
            public double SampledPropellantUsed;
            public double SampledRcsPropellantUsed;
            public double SampledEnginePropellantUsed;
            public double PressureTime;
            public readonly double[] AxisAnglePressureTime = new double[3];
            public readonly double[] AxisMaxAngle = new double[3];
            public readonly double[] AxisDragWorkOnObservedPath = new double[3];
            public readonly AerobrakeLiftTracking Lift = new();

            public void Include(AerobrakeActualState state, AerobrakeActualState previous)
            {
                double sampleGap = state.Time - previous.Time;
                Lift.Include(previous, state, state.Altitude < ClosestAltitude);
                if (state.Altitude < ClosestAltitude)
                {
                    ClosestAltitude = state.Altitude;
                    ClosestSpeed = state.Speed;
                    ClosestState = state;
                }
                if (!PeakPressureState.HasValue || state.DynamicPressure > PeakDynamicPressure)
                    PeakPressureState = state;
                PeakDynamicPressure = Math.Max(PeakDynamicPressure, state.DynamicPressure);
                PeakMeasuredAcceleration = Math.Max(PeakMeasuredAcceleration, state.MeasuredAcceleration);
                PeakThrust = Math.Max(PeakThrust, state.Thrust);
                MaxSampleGap = Math.Max(MaxSampleGap, sampleGap);
                if (state.Diagnostics is not { } current || previous.Diagnostics is not { } prior
                    || !(state.Mass > 0) || !(previous.Mass > 0)
                    || current.IsOnRails || prior.IsOnRails
                    || !current.EnvironmentMatchesBody || !prior.EnvironmentMatchesBody) return;

                DiagnosticsCoverageSeconds += sampleGap;
                // Duty cycles describe the just-applied step; nozzle performance is sampled at its endpoint.
                ThrustWork += current.ThrustPower(state.Mass) * sampleGap;
                RcsWork += double3.Dot(current.AverageRcsThrustBody, current.InertialVelocityBody) / state.Mass * sampleGap;
                EngineWork += double3.Dot(current.AverageEngineThrustBody, current.InertialVelocityBody) / state.Mass * sampleGap;
                SampledPropellantUsed += current.AveragePropellantFlow * sampleGap;
                SampledRcsPropellantUsed += current.AverageRcsPropellantFlow * sampleGap;
                SampledEnginePropellantUsed += current.AverageEnginePropellantFlow * sampleGap;
                MeasuredWork += 0.5 * (prior.MeasuredPower + current.MeasuredPower) * sampleGap;
                PeakAverageThrust = Math.Max(PeakAverageThrust, current.AverageThrustBody.Length());
                PeakEndpointThrust = Math.Max(PeakEndpointThrust, current.EndpointThrustBody.Length());
                PressureTime += 0.5 * (previous.DynamicPressure + state.DynamicPressure) * sampleGap;
                for (int i = 0; i < AxisDragWorkOnObservedPath.Length; i++)
                {
                    if (!Prediction.Estimate.Inputs[i].Selected) continue;
                    double priorAngle = AxisAngle(prior, i), currentAngle = AxisAngle(current, i);
                    AxisAnglePressureTime[i] += 0.5 * (priorAngle * previous.DynamicPressure + currentAngle * state.DynamicPressure) * sampleGap;
                    if (state.DynamicPressure > 0) AxisMaxAngle[i] = Math.Max(AxisMaxAngle[i], currentAngle);
                    AxisDragWorkOnObservedPath[i] += 0.5 * (AxisLossRate(previous, i) + AxisLossRate(state, i)) * sampleGap;
                }
            }

            private double AxisAngle(AerobrakeDiagnostics diagnostics, int axis)
            {
                double3 direction = GetAerobrakeAxisVector(axis, Prediction.Estimate.AxisDirections[axis]);
                return Math.Acos(Math.Clamp(double3.Dot(direction, diagnostics.AirDirectionBody), -1, 1)) * (180 / Math.PI);
            }

            private double AxisLossRate(AerobrakeActualState state, int axis)
            {
                if (!state.Inside || state.Diagnostics is not { AirSpeed: > 0 } diagnostics) return 0;
                double cdAOverMass = Prediction.Estimate.Inputs[axis].CdAOverMassAt(
                    state.Altitude, diagnostics.AirSpeed, state.Time - EntryTime);
                double acceleration = state.DynamicPressure * cdAOverMass;
                double saturation = 1 / (1 + acceleration * Prediction.Estimate.PhysicsStepSeconds / diagnostics.AirSpeed);
                return acceleration * saturation * double3.Dot(diagnostics.AirDirectionBody, diagnostics.InertialVelocityBody);
            }
        }

        private sealed record CompletedAerobrakePass(
            string SystemId, string VesselId, AerobrakeObservedPass Pass, AerobrakeActualState After, double ExitTime);

        private sealed class AerobrakeHistory
        {
            public readonly Dictionary<Celestial, AerobrakePrediction> Predictions = new();
            public AerobrakeActualState? Previous;
            public AerobrakeObservedPass? Active;
            public CompletedAerobrakePass? Completed;
            public string Message = "No completed atmospheric pass recorded.";

            public void ResetSamples()
            {
                if (Active != null) Message = "Incomplete pass discarded before an atmospheric exit was observed.";
                Previous = null;
                Active = null;
            }

            public void DiscardUnfinished()
            {
                ResetSamples();
                Predictions.Clear();
                Message = Completed == null ? "No completed atmospheric pass recorded." : "Last completed pass is ready to save.";
            }

            public void Observe(string systemId, string vesselId, AerobrakeActualState state, bool contact)
            {
                if (Previous is not { } previous)
                {
                    Previous = state;
                    return;
                }
                if (state.Time == previous.Time) return;
                if (state.Time < previous.Time)
                {
                    Completed = null;
                    DiscardUnfinished();
                    Previous = state;
                    Message = "Pass history discarded after a time rewind.";
                    return;
                }
                if (!ReferenceEquals(previous.Body, state.Body))
                {
                    // Keep estimates for upcoming bodies across SOI changes.
                    ResetSamples();
                    Previous = state;
                    return;
                }
                if (state.Mu != previous.Mu || state.Radius != previous.Radius
                    || state.AtmosphereHeight != previous.AtmosphereHeight || contact)
                {
                    DiscardUnfinished();
                    Previous = contact ? null : state;
                    Message = "Incomplete pass discarded (state/body changed or surface contact).";
                    return;
                }

                if (Active == null && !previous.Inside && state.Inside && state.RadialSpeed < 0)
                {
                    if (Predictions.TryGetValue(state.Body, out AerobrakePrediction? prediction))
                    {
                        Active = new AerobrakeObservedPass(previous, prediction, CrossingTime(previous, state));
                        Message = "Atmospheric pass in progress; prediction frozen at entry.";
                    }
                    else
                    {
                        Message = "No pre-entry estimate captured. View the estimates before the next entry.";
                    }
                }
                if (Active is { } pass)
                {
                    pass.Include(state, previous);
                    if (!state.Inside)
                    {
                        if (previous.Inside && state.RadialSpeed > 0)
                        {
                            pass.Lift.Finish(state);
                            Completed = new CompletedAerobrakePass(systemId, vesselId, pass, state, CrossingTime(previous, state));
                            Message = "Atmospheric pass completed; ready to save.";
                        }
                        else
                        {
                            Message = "Incomplete pass discarded: no outbound atmospheric exit.";
                        }
                        Active = null;
                        Predictions.Clear();
                    }
                }
                Previous = state;
            }

            private static double CrossingTime(AerobrakeActualState from, AerobrakeActualState to)
            {
                double fraction = (from.AtmosphereHeight - from.Altitude) / (to.Altitude - from.Altitude);
                return from.Time + Math.Clamp(fraction, 0, 1) * (to.Time - from.Time);
            }
        }

        private static readonly Dictionary<Vehicle, AerobrakeHistory> aerobrakeHistories = new();

        private static AerobrakeHistory GetAerobrakeHistory(Vehicle vessel)
        {
            if (!aerobrakeHistories.TryGetValue(vessel, out AerobrakeHistory? history))
                aerobrakeHistories[vessel] = history = new AerobrakeHistory();
            return history;
        }

        private static void ResetAerobrakeTracking(bool clearCompleted)
        {
            if (clearCompleted) aerobrakeHistories.Clear();
            else if (selectedVesselObject != null && aerobrakeHistories.TryGetValue(selectedVesselObject, out AerobrakeHistory? history))
                history.DiscardUnfinished();
        }

        private static void RememberAerobrakePrediction(Vehicle vessel, CelestialEncounter encounter, RefinedAerobrakeEstimate estimate)
        {
            AerobrakeHistory history = GetAerobrakeHistory(vessel);
            if (history.Active != null) return;
            if (vessel.Parent == encounter.Celestial
                && (!encounter.IsCurrentBody || vessel.GetBarometricAltitude() < estimate.Atmosphere.Height)) return;
            if (selectedVesselEncounters.Any(other => ReferenceEquals(other.Celestial, encounter.Celestial)
                && other.ClosestApproachTime < encounter.ClosestApproachTime)) return;
            if (!estimate.Axes.Any(axis => axis.Selected))
            {
                history.Predictions.Remove(encounter.Celestial);
                return;
            }
            history.Predictions[encounter.Celestial] = new AerobrakePrediction(encounter, estimate,
                Universe.GetElapsedSeconds(), vessel.Props.TotalMass, vessel.Parts.Count, vessel.Props.TotalSurfaceArea,
                GetVehicleAeroSurface(vessel) == null ? "directional CdA + skin" : "game surface flow");
        }

        [StarMapAfterOnFrame]
        public void OnAerobrakeTrackingFrame(double currentPlayerTime, double dtPlayer)
        {
            RefreshSelectedVesselState();
            Vehicle? vessel = selectedVesselObject;
            CelestialSystem? system = Universe.CurrentSystem;
            if (vessel == null || system == null) return;
            AerobrakeHistory history = GetAerobrakeHistory(vessel);
            if (vessel.IsDisposed || vessel.FlightPlan.Patches.Count == 0)
            {
                history.DiscardUnfinished();
                return;
            }
            if (vessel.Parent is not Celestial body || body.GetPhysicalAtmosphere() is not { Height: > 0 } atmosphere)
            {
                history.ResetSamples();
                return;
            }
            StateVectors state = vessel.Orbit.StateVectors;
            double radius = body.MeanRadius;
            double distance = state.PositionCci.Length();
            if (!(distance > 0) || !double.IsFinite(distance) || !double.IsFinite(state.VelocityCci.LengthSquared()))
            {
                history.DiscardUnfinished();
                history.Message = "Pass tracking paused: invalid vehicle state.";
                return;
            }
            double altitude = distance - radius;
            double3 airVelocity = state.VelocityCci - double3.Cross(((IParentBody)body).GetAngularVelocityCci(), state.PositionCci);
            double density = altitude >= atmosphere.Height ? 0
                : atmosphere.ComputeDensityAtAltitude(ClampToAtmosphere(atmosphere, altitude));
            double q = 0.5 * density * airVelocity.LengthSquared();
            AerobrakeDiagnostics diagnostics = CaptureAerobrakeDiagnostics(vessel, body, state, airVelocity, density);
            var sample = new AerobrakeActualState(body, state.StateTime.Seconds(), atmosphere.Height,
                ((IParentBody)body).Mu, radius, state.PositionCci, state.VelocityCci, vessel.Props.TotalMass,
                vessel.PropellantMass, vessel.Parts.Count, vessel.Props.TotalSurfaceArea,
                vessel.Orbit.Periapsis - radius, vessel.Orbit.Apoapsis - radius,
                q, vessel.AccelerationBody.Length(), diagnostics.NominalThrustBody.Length())
            {
                Diagnostics = diagnostics
            };
            history.Observe(system.Id, vessel.Id, sample, vessel.Situation.HasAnyContact());
        }

        private static AerobrakeDiagnostics CaptureAerobrakeDiagnostics(
            Vehicle vessel, Celestial body, StateVectors state, double3 airVelocity, double profileDensity)
        {
            double3 nominal = double3.Zero, endpoint = double3.Zero, average = double3.Zero;
            double3 rcs = double3.Zero, engines = double3.Zero;
            double propellantFlow = 0, rcsFlow = 0, engineFlow = 0;
            foreach (var nozzle in vessel.Parts.RocketNozzles.ModulesAndStates)
            {
                ref readonly RocketNozzleState nozzleState = ref nozzle.State;
                var loads = GetAerobrakeNozzleLoads(nozzleState);
                nominal += loads.PerformanceForce;
                endpoint += loads.EndpointForce;
                double3 averageForce = loads.AverageForce;
                double averageFlow = loads.AverageFlow;
                average += averageForce;
                propellantFlow += averageFlow;
                switch (nozzle.Module.Rocket?.Controller)
                {
                    case ThrusterController:
                        rcs += averageForce;
                        rcsFlow += averageFlow;
                        break;
                    case EngineController:
                        engines += averageForce;
                        engineFlow += averageFlow;
                        break;
                }
            }
            doubleQuat cci2Cce = ((IParentBody)body).GetCci2Cce();
            doubleQuat cce2Body = vessel.Body2Cce.Inverse();
            double3 ToBody(double3 vector) => vector.Transform(cci2Cce).Transform(cce2Body);
            ref readonly PhysicsEnvironment environment = ref vessel.PhysicsEnvironment;
            return new AerobrakeDiagnostics(ToBody(airVelocity), ToBody(state.VelocityCci),
                ToBody(state.PositionCci.NormalizeOrZero()), vessel.AccelerationBody, nominal, endpoint, average,
                vessel.BodyRates, environment.AtmosphericDensity, profileDensity, environment.AtmosphericTemperature,
                environment.SpeedOfSound, Universe.GetLastSimStep().DeltaTime,
                vessel.KinematicMeasurements.DeltaTime, ReferenceEquals(environment.ClosestParent, body),
                rcs, engines, propellantFlow, rcsFlow, engineFlow, vessel.Situation.IsOnRails());
        }

        private static (double3 PerformanceForce, double3 EndpointForce, double3 AverageForce, double AverageFlow)
            GetAerobrakeNozzleLoads(RocketNozzleState state)
        {
            double3 force = double3.Unpack(state.Performance.TotalThrust * state.ThrustDirectionVehicleAsmb);
            // Performance already includes chamber-pressure/throttle effects; ThrustFraction is not a duty cycle.
            double3 endpointForce = state.ThrustTime > 0 && state.ThrustFraction > 0 ? force : double3.Zero;
            return (force, endpointForce, force * state.DutyCycle, state.Performance.MassFlowRate * state.DutyCycle);
        }

        private static void DrawAerobrakeLogControls(Vehicle vessel)
        {
            AerobrakeHistory history = GetAerobrakeHistory(vessel);
            ImGui.BeginDisabled(history.Completed == null);
            if (ImGui.Button("Save last completed aerobrake to CSV"))
                SaveCompletedAerobrakePass(history);
            ImGui.EndDisabled();
            ImGui.TextWrapped(history.Message);
            ImGui.TextWrapped("Tracks the selected vessel from atmospheric entry to exit, even with this window closed. View an estimate before entry.");
        }

        private static void SaveCompletedAerobrakePass(AerobrakeHistory history)
        {
            if (history.Completed is not { } completed)
            {
                history.Message = "Nothing saved: no completed atmospheric pass.";
                return;
            }
            if (string.IsNullOrWhiteSpace(dllDir))
            {
                history.Message = "Cannot save aerobrake log: mod directory is unavailable.";
                Console.WriteLine("Compendium: " + history.Message);
                return;
            }
            string path = Path.Combine(dllDir, "Logs", AerobrakeLogFileName);
            try
            {
                AppendAerobrakeLog(path, completed);
                history.Message = "Saved last completed pass to " + path
                    + (completed.Pass.Lift.Samples.Count > 0 ? " and lift samples to " + AerobrakeLiftLogFileName : " (no lift samples available).")
                    + (completed.Pass.Lift.TraceCapped ? " Lift trace capped; all-frame aggregates retained." : "");
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                history.Message = "Failed to save aerobrake logs (either CSV may contain a partial write): " + ex.Message;
                Console.WriteLine($"Compendium: Failed to append {path}: {ex}");
            }
        }

        private static void AppendAerobrakeLog(string path, CompletedAerobrakePass completed)
        {
            List<(string Name, object? Value)> fields = BuildAerobrakeLogFields(completed);
            string header = string.Join(",", fields.Select(field => field.Name));
            ValidateAerobrakeCsvHeader(path, header);
            var samples = completed.Pass.Lift.Samples;
            string liftPath = Path.Combine(Path.GetDirectoryName(path)!, AerobrakeLiftLogFileName);
            string recordId = (string)fields.First(field => field.Name == "record_id").Value!;
            string? liftHeader = samples.Count > 0
                ? string.Join(",", BuildAerobrakeLiftTraceFields(completed, samples[0], recordId).Select(field => field.Name)) : null;
            if (liftHeader != null) ValidateAerobrakeCsvHeader(liftPath, liftHeader);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (liftHeader != null)
                AppendAerobrakeCsvRows(liftPath, liftHeader, samples.Select(sample =>
                    BuildAerobrakeLiftTraceFields(completed, sample, recordId).Select(field => field.Value)));
            AppendAerobrakeCsvRows(path, header, new[] { fields.Select(field => field.Value) });
        }

        private static void ValidateAerobrakeCsvHeader(string path, string header)
        {
            if (File.Exists(path) && new FileInfo(path).Length > 0 && File.ReadLines(path).FirstOrDefault() != header)
                throw new InvalidDataException("Existing CSV header does not match: " + path);
        }

        private static void AppendAerobrakeCsvRows(string path, string header, IEnumerable<IEnumerable<object?>> rows)
        {
            ValidateAerobrakeCsvHeader(path, header);
            bool hasHeader = File.Exists(path) && new FileInfo(path).Length > 0;
            using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
            using var writer = new StreamWriter(stream, new UTF8Encoding(false));
            if (!hasHeader) writer.WriteLine(header);
            foreach (var row in rows) writer.WriteLine(string.Join(",", row.Select(AerobrakeCsvValue)));
        }

        private static string AerobrakeCsvValue(object? value)
        {
            string text = value switch
            {
                null => "",
                double number => double.IsFinite(number) ? number.ToString("R", CultureInfo.InvariantCulture) : "",
                IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
                _ => value.ToString() ?? ""
            };
            return "\"" + text.Replace("\"", "\"\"").Replace("\r", " ").Replace("\n", " ") + "\"";
        }

        private static List<(string Name, object? Value)> BuildAerobrakeLogFields(CompletedAerobrakePass completed)
        {
            AerobrakeObservedPass pass = completed.Pass;
            AerobrakeActualState before = pass.Before, after = completed.After;
            AerobrakePrediction prediction = pass.Prediction;
            RefinedAerobrakeEstimate estimate = prediction.Estimate;
            double actualEnergyLoss = before.Energy - after.Energy;
            double actualSpeedLoss = before.AtmosphereTopSpeed - after.AtmosphereTopSpeed;
            double entryEnergy = ComputeEntryEnergy(estimate.Mu, estimate.SpecificAngularMomentum, estimate.Radius + estimate.PeriapsisAltitude);
            var fields = new List<(string Name, object? Value)>();
            void Add(string name, object? value) => fields.Add((name, value));
            Add("logged_utc", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            Add("record_id", Guid.NewGuid().ToString("N"));
            Add("game_version", typeof(Vehicle).Assembly.GetName().Version?.ToString());
            Add("log_schema_version", 7);
            Add("system", completed.SystemId);
            Add("vehicle", completed.VesselId);
            Add("celestial", prediction.Encounter.CelestialId);
            Add("prediction_game_seconds", prediction.Time);
            Add("prediction_is_estimated_encounter", prediction.Encounter.IsEstimate);
            Add("prediction_closest_game_seconds", estimate.ClosestApproachTime.Seconds());
            Add("prediction_plan_closest_altitude_m", prediction.Encounter.ClosestAltitude);
            Add("prediction_plan_closest_speed_m_s", prediction.Encounter.SpeedAtClosestApproach);
            Add("prediction_height_source", estimate.UsesOrbitPeriapsis ? "realtime_orbit" : "trial_slider");
            Add("prediction_chosen_periapsis_m", estimate.PeriapsisAltitude);
            Add("prediction_plan_energy_j_kg", estimate.SpecificOrbitalEnergy);
            Add("prediction_entry_energy_j_kg", entryEnergy);
            Add("prediction_angular_momentum_m2_s", estimate.SpecificAngularMomentum);
            Add("prediction_mass_kg", prediction.Mass);
            Add("prediction_parts", prediction.Parts);
            Add("prediction_surface_area_m2", prediction.SurfaceArea);
            Add("prediction_drag_model", prediction.DragModel);
            Add("prediction_altitude_grid", estimate.Grid.AltitudeCount);
            Add("prediction_speed_grid", estimate.Grid.SpeedCount);
            Add("prediction_step_fraction", estimate.Grid.StepFractionOfHeight);
            Add("prediction_physics_step_s", estimate.PhysicsStepSeconds);
            Add("prediction_atmosphere_spin_rad_s", estimate.AtmosphereSpinRate);
            Add("body_mu_m3_s2", before.Mu);
            Add("body_radius_m", before.Radius);
            Add("atmosphere_height_m", before.AtmosphereHeight);
            AddState("pre", before);
            AddState("post", after);
            Add("actual_entry_game_seconds_interpolated", pass.EntryTime);
            Add("actual_exit_game_seconds_interpolated", completed.ExitTime);
            Add("actual_duration_s", completed.ExitTime - pass.EntryTime);
            Add("actual_energy_lost_j_kg", actualEnergyLoss);
            Add("actual_top_equivalent_speed_lost_m_s", actualSpeedLoss);
            Add("actual_sampled_speed_lost_m_s", before.Speed - after.Speed);
            Add("actual_sampled_peak_q_pa", pass.PeakDynamicPressure);
            Add("actual_sampled_peak_acceleration_m_s2", pass.PeakMeasuredAcceleration);
            Add("actual_sampled_peak_nominal_net_nozzle_thrust_n", pass.PeakThrust);
            Add("actual_sampled_closest_altitude_m", pass.ClosestAltitude);
            Add("actual_sampled_closest_speed_m_s", pass.ClosestSpeed);
            Add("actual_max_sample_gap_s", pass.MaxSampleGap);
            bool hasDiagnostics = pass.DiagnosticsCoverageSeconds > 0;
            Add("diagnostics_coverage_s", pass.DiagnosticsCoverageSeconds);
            Add("actual_sampled_peak_average_thrust_n", hasDiagnostics ? pass.PeakAverageThrust : null);
            Add("actual_sampled_peak_endpoint_thrust_n", hasDiagnostics ? pass.PeakEndpointThrust : null);
            Add("actual_sampled_thrust_work_j_kg", hasDiagnostics ? pass.ThrustWork : null);
            Add("actual_sampled_rcs_work_j_kg", hasDiagnostics ? pass.RcsWork : null);
            Add("actual_sampled_engine_work_j_kg", hasDiagnostics ? pass.EngineWork : null);
            Add("actual_sampled_unclassified_thrust_work_j_kg", hasDiagnostics ? pass.ThrustWork - pass.RcsWork - pass.EngineWork : null);
            Add("actual_sampled_nozzle_propellant_used_kg", hasDiagnostics ? pass.SampledPropellantUsed : null);
            Add("actual_sampled_rcs_propellant_used_kg", hasDiagnostics ? pass.SampledRcsPropellantUsed : null);
            Add("actual_sampled_engine_propellant_used_kg", hasDiagnostics ? pass.SampledEnginePropellantUsed : null);
            Add("actual_sampled_unclassified_propellant_used_kg", hasDiagnostics ? pass.SampledPropellantUsed - pass.SampledRcsPropellantUsed - pass.SampledEnginePropellantUsed : null);
            Add("actual_sampled_measured_nongrav_work_j_kg", hasDiagnostics ? pass.MeasuredWork : null);
            Add("actual_energy_balance_residual_j_kg", hasDiagnostics ? -actualEnergyLoss - pass.MeasuredWork : null);
            Add("actual_loss_plus_sampled_thrust_work_j_kg", hasDiagnostics ? actualEnergyLoss + pass.ThrustWork : null);
            AddAerobrakeLiftSummary(fields, completed);
            AddDiagnostics("pre", before);
            AddDiagnostics("post", after);
            if (pass.ClosestState is { } closest) AddDiagnostics("closest", closest);
            else AddDiagnostics("closest", default);
            if (pass.PeakPressureState is { } peakPressure) AddDiagnostics("peak_q", peakPressure);
            else AddDiagnostics("peak_q", default);
            for (int i = 0; i < aerobrakeAxisNames.Length; i++)
            {
                RefinedAerobrakeAxis axis = estimate.Axes[i];
                AerobrakePassResult result = axis.Pass;
                bool selected = axis.Selected;
                bool finished = selected && result.Completed;
                AerobrakeAxisInput input = estimate.Inputs[i];
                string prefix = aerobrakeAxisNames[i].ToLowerInvariant() + "_";
                Add(prefix + "direction", selected ? axis.Label : "off");
                Add(prefix + "rcs_use", selected ? (input.EstimateRcsUse ? "Moderate" : "None") : null);
                Add(prefix + "rcs_mass_flow_kg_s", selected ? input.RcsMassFlowRate : null);
                Add(prefix + "rcs_propellant_budget_kg", selected ? input.RcsPropellantMass : null);
                Add(prefix + "predicted_rcs_propellant_used_kg", finished ? input.RcsPropellantUsedAt(result.Duration) : null);
                Add(prefix + "predicted_final_mass_kg", finished ? input.MassAt(result.Duration) : null);
                Add(prefix + "completed", selected ? result.Completed : null);
                Add(prefix + "impacted", selected ? result.Impacted : null);
                Add(prefix + "predicted_energy_lost_j_kg", finished ? result.EnergyLost : null);
                Add(prefix + "energy_loss_error_j_kg", finished ? result.EnergyLost - actualEnergyLoss : null);
                Add(prefix + "predicted_final_energy_j_kg", finished ? entryEnergy - result.EnergyLost : null);
                Add(prefix + "predicted_speed_lost_m_s", finished ? result.SpeedLost : null);
                Add(prefix + "speed_loss_error_m_s", finished ? result.SpeedLost - actualSpeedLoss : null);
                Add(prefix + "predicted_peak_q_pa", selected ? result.PeakDynamicPressure : null);
                Add(prefix + "predicted_peak_deceleration_m_s2", selected ? result.PeakDeceleration : null);
                Add(prefix + "predicted_duration_s", finished ? result.Duration : null);
                Add(prefix + "predicted_closest_altitude_m", finished ? result.ClosestAltitude : null);
                Add(prefix + "predicted_closest_speed_m_s", finished ? result.ClosestSpeed : null);
                Add(prefix + "predicted_post_periapsis_m", finished ? result.PeriapsisAltitudeAfter : null);
                Add(prefix + "predicted_post_apoapsis_m", finished ? result.ApoapsisAltitude : null);
                Add(prefix + "sampled_drag_work_on_observed_path_j_kg", selected && hasDiagnostics ? pass.AxisDragWorkOnObservedPath[i] : null);
                Add(prefix + "energy_loss_error_after_thrust_work_j_kg", finished && hasDiagnostics ? result.EnergyLost - actualEnergyLoss - pass.ThrustWork : null);
                Add(prefix + "q_weighted_airflow_axis_angle_deg", selected && pass.PressureTime > 0 ? pass.AxisAnglePressureTime[i] / pass.PressureTime : null);
                Add(prefix + "max_airflow_axis_angle_deg", selected && pass.PressureTime > 0 ? pass.AxisMaxAngle[i] : null);
                AddAxisAtState(prefix + "at_closest", pass.ClosestState, i, selected);
                AddAxisAtState(prefix + "at_peak_q", pass.PeakPressureState, i, selected);
            }
            return fields;

            void AddAxisAtState(string prefix, AerobrakeActualState? sample, int axis, bool selected)
            {
                double? cdA = null;
                double? acceleration = null;
                if (selected && sample is { Diagnostics: { AirSpeed: > 0 } diagnostics } state)
                {
                    AerobrakeAxisInput input = estimate.Inputs[axis];
                    cdA = input.CdAOverMassAt(state.Altitude, diagnostics.AirSpeed) * input.Mass;
                    double cdAOverMass = input.CdAOverMassAt(state.Altitude, diagnostics.AirSpeed, state.Time - pass.EntryTime);
                    double rawAcceleration = state.DynamicPressure * cdAOverMass;
                    acceleration = rawAcceleration / (1 + rawAcceleration * estimate.PhysicsStepSeconds / diagnostics.AirSpeed);
                }
                Add(prefix + "_frozen_cda_m2", cdA);
                Add(prefix + "_frozen_drag_acceleration_m_s2", acceleration);
            }

            void AddDiagnostics(string prefix, AerobrakeActualState state)
            {
                AddAerobrakeLiftSnapshot(fields, prefix, state);
                AerobrakeDiagnostics? data = state.Diagnostics;
                Add(prefix + "_diagnostic_game_seconds", data.HasValue ? state.Time : null);
                Add(prefix + "_air_speed_m_s", data?.AirSpeed);
                Add(prefix + "_density_kg_m3", data?.Density);
                Add(prefix + "_profile_density_kg_m3", data?.ProfileDensity);
                Add(prefix + "_temperature_k", data?.Temperature);
                Add(prefix + "_mach", data is { SpeedOfSound: > 0 } d ? d.AirSpeed / d.SpeedOfSound : null);
                Add(prefix + "_sim_step_s", data?.SimStepSeconds);
                Add(prefix + "_measurement_s", data?.MeasurementSeconds);
                Add(prefix + "_environment_matches_body", data?.EnvironmentMatchesBody);
                Add(prefix + "_is_on_rails", data?.IsOnRails);
                AddVector(prefix + "_air_direction_body", data?.AirDirectionBody);
                AddVector(prefix + "_body_rates_rad_s", data?.BodyRates);
                AddVector(prefix + "_measured_acceleration_body_m_s2", data?.MeasuredAccelerationBody);
                AddVector(prefix + "_nominal_net_nozzle_thrust_body_n", data?.NominalThrustBody);
                AddVector(prefix + "_endpoint_thrust_body_n", data?.EndpointThrustBody);
                AddVector(prefix + "_average_thrust_body_n", data?.AverageThrustBody);
                AddVector(prefix + "_average_rcs_thrust_body_n", data?.AverageRcsThrustBody);
                AddVector(prefix + "_average_engine_thrust_body_n", data?.AverageEngineThrustBody);
                Add(prefix + "_average_nozzle_propellant_flow_kg_s", data?.AveragePropellantFlow);
                Add(prefix + "_average_rcs_propellant_flow_kg_s", data?.AverageRcsPropellantFlow);
                Add(prefix + "_average_engine_propellant_flow_kg_s", data?.AverageEnginePropellantFlow);
                double? opposingAcceleration = data?.OpposingAcceleration(state.Mass);
                Add(prefix + "_residual_opposing_acceleration_m_s2", opposingAcceleration);
                Add(prefix + "_residual_effective_cda_m2", state.DynamicPressure > 0 ? opposingAcceleration * state.Mass / state.DynamicPressure : null);
                Add(prefix + "_residual_radial_acceleration_m_s2", data is { } radial
                    ? double3.Dot(radial.ResidualAcceleration(state.Mass), radial.RadialDirectionBody) : null);
                Add(prefix + "_residual_lateral_acceleration_m_s2", data is { } lateral
                    ? (lateral.ResidualAcceleration(state.Mass) + lateral.OpposingAcceleration(state.Mass) * lateral.AirDirectionBody).Length() : null);
            }

            void AddVector(string prefix, double3? vector)
            {
                Add(prefix + "_x", vector?.X);
                Add(prefix + "_y", vector?.Y);
                Add(prefix + "_z", vector?.Z);
            }

            void AddState(string prefix, AerobrakeActualState state)
            {
                Add(prefix + "_game_seconds", state.Time);
                Add(prefix + "_altitude_m", state.Altitude);
                Add(prefix + "_speed_m_s", state.Speed);
                Add(prefix + "_radial_speed_m_s", state.RadialSpeed);
                Add(prefix + "_energy_j_kg", state.Energy);
                Add(prefix + "_angular_momentum_m2_s", state.AngularMomentum);
                Add(prefix + "_mass_kg", state.Mass);
                Add(prefix + "_propellant_kg", state.PropellantMass);
                Add(prefix + "_parts", state.Parts);
                Add(prefix + "_surface_area_m2", state.SurfaceArea);
                Add(prefix + "_periapsis_m", state.PeriapsisAltitude);
                Add(prefix + "_apoapsis_m", state.ApoapsisAltitude);
                Add(prefix + "_position_cci_x_m", state.Position.X);
                Add(prefix + "_position_cci_y_m", state.Position.Y);
                Add(prefix + "_position_cci_z_m", state.Position.Z);
                Add(prefix + "_velocity_cci_x_m_s", state.Velocity.X);
                Add(prefix + "_velocity_cci_y_m_s", state.Velocity.Y);
                Add(prefix + "_velocity_cci_z_m_s", state.Velocity.Z);
            }
        }
    }
}
