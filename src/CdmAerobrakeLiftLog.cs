using Brutal.Numerics;

namespace Compendium
{
    public partial class Compendium
    {
        private const string AerobrakeLiftLogFileName = "aerobrake-lift-samples-v1.csv";
        private const double AerobrakeLiftSampleIntervalSeconds = 5;
        private const int AerobrakeLiftSampleLimit = 4096;

        private readonly record struct AerobrakeLiftDiagnostic(
            double3 OutwardAxis, double3 OrbitNormal, double3 RawSide, double3 SubtractedSide,
            double RawOutward, double SubtractedOutward, double RawNormal, double SubtractedNormal,
            double? TotalPeriapsisRate, double? SidePeriapsisRate, double? SubtractedSidePeriapsisRate,
            bool NoSampledThrust);

        private static AerobrakeLiftDiagnostic? GetAerobrakeLiftDiagnostic(AerobrakeActualState state)
        {
            if (state.Diagnostics is not { AirSpeed: > 0, IsOnRails: false, EnvironmentMatchesBody: true } data
                || !(state.Mass > 0) || !double.IsFinite(state.Mass)
                || !double.IsFinite(data.MeasuredAccelerationBody.LengthSquared())
                || !double.IsFinite(data.AverageThrustBody.LengthSquared())) return null;
            double3 air = data.AirDirectionBody;
            double3 outward = data.RadialDirectionBody - double3.Dot(data.RadialDirectionBody, air) * air;
            double3 normal = double3.Cross(data.RadialDirectionBody, data.InertialVelocityBody);
            double outwardLength = outward.Length(), normalLength = normal.Length();
            if (!(outwardLength > 1e-6) || !(normalLength > 1e-6)
                || !double.IsFinite(outwardLength) || !double.IsFinite(normalLength)) return null;
            outward /= outwardLength;
            normal /= normalLength;
            double3 measured = data.MeasuredAccelerationBody;
            double3 residual = measured - data.AverageThrustBody / state.Mass;
            double3 side = measured - double3.Dot(measured, air) * air;
            double3 residualSide = residual - double3.Dot(residual, air) * air;
            bool quiet = data.AveragePropellantFlow == 0
                && data.AverageThrustBody.LengthSquared() < 1e-12
                && data.EndpointThrustBody.LengthSquared() < 1e-12;
            return new AerobrakeLiftDiagnostic(outward, normal, side, residualSide,
                double3.Dot(side, outward), double3.Dot(residualSide, outward),
                double3.Dot(side, normal), double3.Dot(residualSide, normal),
                ComputeAerobrakePeriapsisRate(state, measured),
                ComputeAerobrakePeriapsisRate(state, side),
                ComputeAerobrakePeriapsisRate(state, residualSide), quiet);
        }

        private static double? ComputeAerobrakePeriapsisRate(AerobrakeActualState state, double3 accelerationBody)
        {
            if (state.Diagnostics is not { } data || !(state.Mu > 0)) return null;
            double3 position = data.RadialDirectionBody * state.Position.Length();
            double3 momentum = double3.Cross(position, data.InertialVelocityBody);
            double h = momentum.Length();
            double muSquared = state.Mu * state.Mu;
            double eSquared = 1 + 2 * state.Energy * h * h / muSquared;
            // Periapsis has no unique first derivative at a circular orbit.
            if (!(h > 0) || !(eSquared > 1e-10)) return null;
            double e = Math.Sqrt(eSquared);
            double energyRate = double3.Dot(data.InertialVelocityBody, accelerationBody);
            double hRate = double3.Dot(momentum / h, double3.Cross(position, accelerationBody));
            double p = h * h / state.Mu;
            double pRate = 2 * h * hRate / state.Mu;
            double eRate = (h * h * energyRate + 2 * state.Energy * h * hRate) / (e * muSquared);
            double rate = pRate / (1 + e) - p * eRate / ((1 + e) * (1 + e));
            return double.IsFinite(rate) ? rate : null;
        }

        private sealed class AerobrakeLiftTracking
        {
            public readonly List<AerobrakeActualState> Samples = new();
            public bool TraceCapped;
            public double CoverageSeconds, PeriapsisCoverageSeconds, QuietPeriapsisCoverageSeconds;
            public double RawOutwardImpulse, SubtractedOutwardImpulse, RawNormalImpulse, SubtractedNormalImpulse;
            public double TotalPeriapsisChange, SidePeriapsisChange, SubtractedSidePeriapsisChange, QuietSidePeriapsisChange;
            public double CoverageToClosest, PeriapsisCoverageToClosest, QuietCoverageToClosest;
            public double OutwardImpulseToClosest, SidePeriapsisChangeToClosest;
            public double SubtractedSidePeriapsisChangeToClosest, QuietSidePeriapsisChangeToClosest;

            public void Include(AerobrakeActualState previous, AerobrakeActualState current, bool closest)
            {
                if (Samples.Count == 0) Record(previous);
                Record(current);
                double dt = current.Time - previous.Time;
                if (dt > 0 && GetAerobrakeLiftDiagnostic(previous) is { } a
                    && GetAerobrakeLiftDiagnostic(current) is { } b)
                {
                    CoverageSeconds += dt;
                    RawOutwardImpulse += 0.5 * (a.RawOutward + b.RawOutward) * dt;
                    SubtractedOutwardImpulse += 0.5 * (a.SubtractedOutward + b.SubtractedOutward) * dt;
                    RawNormalImpulse += 0.5 * (a.RawNormal + b.RawNormal) * dt;
                    SubtractedNormalImpulse += 0.5 * (a.SubtractedNormal + b.SubtractedNormal) * dt;
                    if (a.TotalPeriapsisRate is { } aTotal && b.TotalPeriapsisRate is { } bTotal
                        && a.SidePeriapsisRate is { } aSide && b.SidePeriapsisRate is { } bSide
                        && a.SubtractedSidePeriapsisRate is { } aSub && b.SubtractedSidePeriapsisRate is { } bSub)
                    {
                        PeriapsisCoverageSeconds += dt;
                        TotalPeriapsisChange += 0.5 * (aTotal + bTotal) * dt;
                        SidePeriapsisChange += 0.5 * (aSide + bSide) * dt;
                        SubtractedSidePeriapsisChange += 0.5 * (aSub + bSub) * dt;
                        if (a.NoSampledThrust && b.NoSampledThrust)
                        {
                            QuietPeriapsisCoverageSeconds += dt;
                            QuietSidePeriapsisChange += 0.5 * (aSide + bSide) * dt;
                        }
                    }
                }
                if (closest)
                {
                    CoverageToClosest = CoverageSeconds;
                    PeriapsisCoverageToClosest = PeriapsisCoverageSeconds;
                    QuietCoverageToClosest = QuietPeriapsisCoverageSeconds;
                    OutwardImpulseToClosest = RawOutwardImpulse;
                    SidePeriapsisChangeToClosest = SidePeriapsisChange;
                    SubtractedSidePeriapsisChangeToClosest = SubtractedSidePeriapsisChange;
                    QuietSidePeriapsisChangeToClosest = QuietSidePeriapsisChange;
                }
            }

            private void Record(AerobrakeActualState state)
            {
                if (!state.Diagnostics.HasValue) return;
                if (Samples.Count > 0 && state.Time - Samples[^1].Time < AerobrakeLiftSampleIntervalSeconds) return;
                if (Samples.Count >= AerobrakeLiftSampleLimit)
                {
                    TraceCapped = true;
                    return;
                }
                Samples.Add(state);
            }

            public void Finish(AerobrakeActualState state)
            {
                if (state.Diagnostics.HasValue && (Samples.Count == 0 || state.Time != Samples[^1].Time))
                    Samples.Add(state);
            }
        }

        private static void AddAerobrakeLiftSummary(List<(string Name, object? Value)> fields, CompletedAerobrakePass completed)
        {
            AerobrakeLiftTracking lift = completed.Pass.Lift;
            bool valid = lift.CoverageSeconds > 0, rates = lift.PeriapsisCoverageSeconds > 0;
            fields.Add(("lift_coverage_s", lift.CoverageSeconds));
            fields.Add(("lift_periapsis_rate_coverage_s", lift.PeriapsisCoverageSeconds));
            fields.Add(("lift_no_sampled_thrust_periapsis_coverage_s", lift.QuietPeriapsisCoverageSeconds));
            fields.Add(("lift_raw_outward_impulse_m_s", valid ? lift.RawOutwardImpulse : null));
            fields.Add(("lift_avg_thrust_subtracted_outward_impulse_m_s", valid ? lift.SubtractedOutwardImpulse : null));
            fields.Add(("lift_raw_orbit_normal_impulse_m_s", valid ? lift.RawNormalImpulse : null));
            fields.Add(("lift_avg_thrust_subtracted_orbit_normal_impulse_m_s", valid ? lift.SubtractedNormalImpulse : null));
            fields.Add(("lift_raw_total_periapsis_change_m", rates ? lift.TotalPeriapsisChange : null));
            fields.Add(("lift_raw_side_periapsis_change_m", rates ? lift.SidePeriapsisChange : null));
            fields.Add(("lift_avg_thrust_subtracted_side_periapsis_change_m", rates ? lift.SubtractedSidePeriapsisChange : null));
            fields.Add(("lift_no_sampled_thrust_side_periapsis_change_m", lift.QuietPeriapsisCoverageSeconds > 0 ? lift.QuietSidePeriapsisChange : null));
            fields.Add(("lift_periapsis_change_closure_m", rates
                ? completed.After.PeriapsisAltitude - completed.Pass.Before.PeriapsisAltitude - lift.TotalPeriapsisChange : null));
            fields.Add(("lift_coverage_to_closest_s", lift.CoverageToClosest));
            fields.Add(("lift_periapsis_coverage_to_closest_s", lift.PeriapsisCoverageToClosest));
            fields.Add(("lift_no_sampled_thrust_coverage_to_closest_s", lift.QuietCoverageToClosest));
            fields.Add(("lift_raw_outward_impulse_to_closest_m_s", lift.CoverageToClosest > 0 ? lift.OutwardImpulseToClosest : null));
            fields.Add(("lift_raw_side_periapsis_change_to_closest_m", lift.PeriapsisCoverageToClosest > 0 ? lift.SidePeriapsisChangeToClosest : null));
            fields.Add(("lift_avg_thrust_subtracted_side_periapsis_change_to_closest_m", lift.PeriapsisCoverageToClosest > 0 ? lift.SubtractedSidePeriapsisChangeToClosest : null));
            fields.Add(("lift_no_sampled_thrust_side_periapsis_change_to_closest_m", lift.QuietCoverageToClosest > 0 ? lift.QuietSidePeriapsisChangeToClosest : null));
            fields.Add(("lift_trace_interval_s", AerobrakeLiftSampleIntervalSeconds));
            fields.Add(("lift_trace_samples", lift.Samples.Count));
            fields.Add(("lift_trace_capped", lift.TraceCapped));
        }

        private static void AddAerobrakeLiftSnapshot(List<(string Name, object? Value)> fields, string prefix, AerobrakeActualState state)
        {
            AerobrakeLiftDiagnostic? lift = GetAerobrakeLiftDiagnostic(state);
            fields.Add((prefix + "_lift_geometry_valid", lift.HasValue));
            fields.Add((prefix + "_lift_no_sampled_thrust", lift?.NoSampledThrust));
            fields.Add((prefix + "_lift_raw_outward_m_s2", lift?.RawOutward));
            fields.Add((prefix + "_lift_avg_thrust_subtracted_outward_m_s2", lift?.SubtractedOutward));
            fields.Add((prefix + "_lift_raw_orbit_normal_m_s2", lift?.RawNormal));
            fields.Add((prefix + "_lift_avg_thrust_subtracted_orbit_normal_m_s2", lift?.SubtractedNormal));
            fields.Add((prefix + "_lift_raw_total_periapsis_rate_m_s", lift?.TotalPeriapsisRate));
            fields.Add((prefix + "_lift_raw_side_periapsis_rate_m_s", lift?.SidePeriapsisRate));
            fields.Add((prefix + "_lift_avg_thrust_subtracted_side_periapsis_rate_m_s", lift?.SubtractedSidePeriapsisRate));
        }

        private static List<(string Name, object? Value)> BuildAerobrakeLiftTraceFields(
            CompletedAerobrakePass completed, AerobrakeActualState state, string recordId)
        {
            var fields = new List<(string Name, object? Value)>
            {
                ("record_id", recordId), ("system", completed.SystemId), ("vehicle", completed.VesselId),
                ("celestial", completed.Pass.Prediction.Encounter.CelestialId),
                ("game_seconds", state.Time), ("seconds_from_entry", state.Time - completed.Pass.EntryTime),
                ("altitude_m", state.Altitude), ("radial_speed_m_s", state.RadialSpeed), ("mass_kg", state.Mass),
                ("periapsis_m", state.PeriapsisAltitude), ("energy_j_kg", state.Energy),
                ("angular_momentum_m2_s", state.AngularMomentum), ("q_pa", state.DynamicPressure),
                ("is_on_rails", state.Diagnostics?.IsOnRails),
                ("environment_matches_body", state.Diagnostics?.EnvironmentMatchesBody),
                ("sim_step_s", state.Diagnostics?.SimStepSeconds), ("measurement_s", state.Diagnostics?.MeasurementSeconds),
                ("average_nozzle_propellant_flow_kg_s", state.Diagnostics?.AveragePropellantFlow)
            };
            AerobrakeLiftDiagnostic? lift = GetAerobrakeLiftDiagnostic(state);
            AddAerobrakeLiftSnapshot(fields, "sample", state);
            void Vector(string name, double3? vector)
            {
                fields.Add((name + "_x", vector?.X));
                fields.Add((name + "_y", vector?.Y));
                fields.Add((name + "_z", vector?.Z));
            }
            Vector("radial_direction_body", state.Diagnostics?.RadialDirectionBody);
            Vector("air_direction_body", state.Diagnostics?.AirDirectionBody);
            Vector("inertial_velocity_body_m_s", state.Diagnostics?.InertialVelocityBody);
            Vector("body_rates_rad_s", state.Diagnostics?.BodyRates);
            Vector("outward_perp_air_axis_body", lift?.OutwardAxis);
            Vector("orbit_normal_body", lift?.OrbitNormal);
            Vector("measured_acceleration_body_m_s2", state.Diagnostics?.MeasuredAccelerationBody);
            Vector("average_thrust_body_n", state.Diagnostics?.AverageThrustBody);
            Vector("endpoint_thrust_body_n", state.Diagnostics?.EndpointThrustBody);
            Vector("raw_side_acceleration_body_m_s2", lift?.RawSide);
            Vector("avg_thrust_subtracted_side_acceleration_body_m_s2", lift?.SubtractedSide);
            return fields;
        }
    }
}
