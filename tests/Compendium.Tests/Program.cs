using Microsoft.VisualBasic.FileIO;
using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

string gameDirectory = args.Length > 0 ? args[0] : @"C:\Program Files\Ahwoo\Games\Kitten Space Agency";
AssemblyLoadContext.Default.Resolving += (_, name) =>
{
    string path = Path.Combine(gameDirectory, name.Name + ".dll");
    return File.Exists(path) ? AssemblyLoadContext.Default.LoadFromAssemblyPath(path) : null;
};
Run();

static void Run()
{
    const BindingFlags staticFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    const BindingFlags instanceFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    Type mod = typeof(Compendium.Compendium);
    Assembly ksa = Assembly.Load("KSA"), numerics = Assembly.Load("Brutal.Numerics");
    Type Nested(string name) => mod.GetNestedType(name, BindingFlags.NonPublic)!;
    object New(string name, params object?[] values) => Activator.CreateInstance(Nested(name), values)!;
    object? Call(string name, params object?[] values) => mod.GetMethod(name, staticFlags)!.Invoke(null, values);
    object? Get(object target, string name) =>
        target.GetType().GetField(name, instanceFlags)?.GetValue(target)
        ?? target.GetType().GetProperty(name, instanceFlags)?.GetValue(target);
    FieldInfo StaticField(string name) => mod.GetField(name, staticFlags)!;
    object Empty(Type type) => RuntimeHelpers.GetUninitializedObject(type);
    int checks = 0;
    void Check(bool success, string message)
    {
        if (!success) throw new Exception(message);
        checks++;
        Console.WriteLine("PASS: " + message);
    }

    MethodInfo lineOffsets = mod.Assembly.GetType("Compendium.AerobrakeAxisRenderer", true)!
        .GetMethod("TryGetParallelLineOffsets", staticFlags)!;
    Type float3Type = numerics.GetType("Brutal.Numerics.float3", true)!;
    dynamic Float3(float x, float y, float z) => Activator.CreateInstance(float3Type, x, y, z)!;
    object screenSize = Activator.CreateInstance(numerics.GetType("Brutal.Numerics.int2", true)!, 1920, 1080)!;
    dynamic camera = Activator.CreateInstance(ksa.GetType("KSA.Camera", true)!, screenSize)!;
    dynamic lineStart = Float3(-1, -0.5f, -10);
    dynamic lineEnd = Float3(2, 1, -20);
    void CheckLineOffsets(string projection)
    {
        object?[] parameters = { camera, lineStart, lineEnd, null, null };
        bool success = (bool)lineOffsets.Invoke(null, parameters)!;
        dynamic startOffset = parameters[3]!;
        dynamic endOffset = parameters[4]!;
        dynamic startSeparation = camera.EgoToScreen(lineStart + startOffset) - camera.EgoToScreen(lineStart - startOffset);
        dynamic endSeparation = camera.EgoToScreen(lineEnd + endOffset) - camera.EgoToScreen(lineEnd - endOffset);
        dynamic lineDirection = camera.EgoToScreen(lineEnd) - camera.EgoToScreen(lineStart);
        Check(success && Math.Abs(startSeparation.Length() - 1) < 0.01
            && Math.Abs(endSeparation.Length() - 1) < 0.01
            && Math.Abs(startSeparation.X * lineDirection.X + startSeparation.Y * lineDirection.Y) < 0.01f * lineDirection.Length(),
            $"{projection} arrow lines are separated by one screen pixel perpendicular to the segment");
    }
    CheckLineOffsets("Perspective");
    camera.SetOrthographic(true);
    CheckLineOffsets("Orthographic");
    object?[] collapsedLine = { camera, lineStart, lineStart, null, null };
    Check(!(bool)lineOffsets.Invoke(null, collapsedLine)!, "A collapsed arrow segment uses the original line");
    camera.SetOrthographic(false);
    object?[] behindCamera = { camera, lineStart, Float3(1, 0, 1), null, null };
    Check(!(bool)lineOffsets.Invoke(null, behindCamera)!, "A segment crossing the camera uses the original line");

    Type vehicleType = ksa.GetType("KSA.Vehicle", true)!;
    Type burnType = ksa.GetType("KSA.Burn", true)!;
    object plannerVehicle = Empty(vehicleType);
    object computer = Activator.CreateInstance(ksa.GetType("KSA.FlightComputer", true)!)!;
    vehicleType.GetProperty("FlightComputer")!.SetValue(plannerVehicle, computer);
    object burnPlan = Get(computer, "BurnPlan")!;
    object TestBurn()
    {
        object burn = Empty(burnType);
        GC.SuppressFinalize(burn);
        burnType.GetField("Vehicle")!.SetValue(burn, plannerVehicle);
        burnType.GetField("Time")!.SetValue(burn, Activator.CreateInstance(ksa.GetType("KSA.UniverseTime", true)!, 100.0));
        return burn;
    }
    object trackedBurn = TestBurn();
    object otherBurn = TestBurn();
    burnPlan.GetType().GetMethod("AddBurn")!.Invoke(burnPlan, new[] { otherBurn });
    Type planner = mod.Assembly.GetType("Compendium.FlightComputerBurnPlanner", true)!;
    MethodInfo removeBurn = planner.GetMethod("TryRemoveBurn", staticFlags)!;
    FieldInfo burnBuffer = ksa.GetType("KSA.InputEvents", true)!.GetField("BurnUpdateBuffer")!;
    object buffer = burnBuffer.GetValue(null)!;
    int bufferCount = (int)Get(buffer, "Count")!;
    object?[] removal = { plannerVehicle, trackedBurn, null };
    Check((bool)removeBurn.Invoke(null, removal)! && (int)Get(burnBuffer.GetValue(null)!, "Count")! == bufferCount,
        "An already-removed burn does not remove a different burn with equal values");
    burnPlan.GetType().GetMethod("AddBurn")!.Invoke(burnPlan, new[] { trackedBurn });
    removal = new object?[] { plannerVehicle, trackedBurn, null };
    Check(!(bool)removeBurn.Invoke(null, removal)! && (string)removal[2]! != string.Empty
        && (int)Get(burnBuffer.GetValue(null)!, "Count")! == bufferCount,
        "An equal earlier burn cannot be removed in place of the tracked burn");
    burnType.GetField("Time")!.SetValue(trackedBurn, Activator.CreateInstance(ksa.GetType("KSA.UniverseTime", true)!, 200.0));
    removal = new object?[] { Empty(vehicleType), trackedBurn, null };
    Check(!(bool)removeBurn.Invoke(null, removal)! && (string)removal[2]! != string.Empty,
        "A different controlled vehicle cannot remove the tracked burn");
    removal = new object?[] { plannerVehicle, trackedBurn, null };
    Check((bool)removeBurn.Invoke(null, removal)! && (string)removal[2]! == string.Empty,
        "Removing a moved tracked burn returns an empty status");
    buffer = burnBuffer.GetValue(null)!;
    object queuedRemoval = ((Array)Get(buffer, "_events")!).GetValue(bufferCount)!;
    Check((int)Get(buffer, "Count")! == bufferCount + 1
        && (bool)Get(queuedRemoval, "DeleteBurn")!
        && ReferenceEquals(Get(queuedRemoval, "Burn"), trackedBurn)
        && ReferenceEquals(Get(queuedRemoval, "FlightComputer"), computer),
        "The game receives a delete event for the exact tracked burn");
    buffer.GetType().GetField("Count")!.SetValue(buffer, bufferCount);
    burnBuffer.SetValue(null, buffer);

    object body = Empty(ksa.GetType("KSA.PlanetaryBody", true)!);
    object atmosphere = Empty(ksa.GetType("KSA.PhysicalAtmosphere", true)!);
    object Vector(double x, double y = 0, double z = 0) =>
        Activator.CreateInstance(numerics.GetType("Brutal.Numerics.double3", true)!, x, y, z)!;
    object Time(double seconds) => Activator.CreateInstance(ksa.GetType("KSA.UniverseTime", true)!, seconds)!;
    object Sample(double time, double altitude, double radialSpeed, double speed = 200, object? sampleBody = null) =>
        New("AerobrakeActualState", sampleBody ?? body, time, 100.0, 1e8, 1000.0,
            Vector(1000 + altitude), Vector(radialSpeed, speed), 1000.0, 100.0, 5,
            20.0, 50.0, 2000.0, altitude < 100 ? 123.5 : 0.0, 2.5, 0.0);
    object DiagnosticSample(double time, double altitude, double radialSpeed, double speed,
        double rcsThrust, bool onRails, bool environmentMatches)
    {
        object sample = Sample(time, altitude, radialSpeed, speed);
        object diagnostics = New("AerobrakeDiagnostics", Vector(200), Vector(200), Vector(0, 1),
            Vector(-0.02), Vector(1000), Vector(rcsThrust), Vector(rcsThrust), Vector(0),
            0.006175, 0.006175, 150.0, 200.0, 0.02, 0.02, environmentMatches,
            Vector(rcsThrust), Vector(0), 0.5, 0.5, 0.0, onRails);
        sample.GetType().GetProperty("Diagnostics")!.SetValue(sample, diagnostics);
        return sample;
    }
    object LiftSample(double time, double altitude, double radialSpeed, double ax, double ay, double az = 0,
        double thrustX = 0, double thrustY = 0, double flow = 0, double speed = 200,
        bool onRails = false, bool environmentMatches = true)
    {
        object sample = Sample(time, altitude, radialSpeed, speed);
        object thrust = Vector(thrustX, thrustY);
        object diagnostics = New("AerobrakeDiagnostics", Vector(radialSpeed, speed), Vector(radialSpeed, speed),
            Vector(1), Vector(ax, ay, az), thrust, thrust, thrust, Vector(0),
            0.006175, 0.006175, 150.0, 200.0, 0.02, 0.02, environmentMatches,
            thrust, Vector(0), flow, flow, 0.0, onRails);
        sample.GetType().GetProperty("Diagnostics")!.SetValue(sample, diagnostics);
        return sample;
    }
    object encounter = New("CelestialEncounter", body, "Earth", Time(100), 1050.0, 50.0,
        200.0, -70000.0, 0.00007, true, false);
    object grid = StaticField("AerobrakeLessAccurateGrid").GetValue(null)!;
    object passResult = New("AerobrakePassResult", 100.5, 3.5, 50.0, 10000.25, 30.0,
        900.0, false, true, 45.0, 48.0, 180.0, 9000.0, double.NaN, double.NaN);
    Array axes = Array.CreateInstance(Nested("RefinedAerobrakeAxis"), 3);
    axes.SetValue(New("RefinedAerobrakeAxis", "+X", true, 50.0, passResult), 0);
    axes.SetValue(New("RefinedAerobrakeAxis", "-Y", true, 50.0,
        New("AerobrakePassResult", 200.0, 5.0, 0.0, 0.0, 50.0, double.NaN, true, false,
            double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN)), 1);
    axes.SetValue(New("RefinedAerobrakeAxis", "Z", false, double.NaN, Activator.CreateInstance(Nested("AerobrakePassResult"))!), 2);
    Array inputs = Array.CreateInstance(Nested("AerobrakeAxisInput"), 3);
    inputs.SetValue(New("AerobrakeAxisInput", true, 0.1, 1000.0, null), 0);
    inputs.SetValue(New("AerobrakeAxisInput", true, 0.1, 1000.0, null), 1);
    object estimate = New("RefinedAerobrakeEstimate", body, atmosphere, 1e8, 1000.0, Time(100),
        50.0, -70000.0, 200000.0, 0.00007, 0.02, grid, new[] { 1, -1, 0 },
        inputs, axes);
    object prediction = New("AerobrakePrediction", encounter, estimate, 1.0, 1000.0, 5, 20.0, "test drag");
    object History(bool withPrediction = true)
    {
        object history = New("AerobrakeHistory");
        if (withPrediction) ((IDictionary)Get(history, "Predictions")!)[body] = prediction;
        return history;
    }
    void Observe(object history, object sample, bool contact = false) =>
        history.GetType().GetMethod("Observe")!.Invoke(history, new[] { "System,\"A\"\n", "Ship,\"B\"\r\n", sample, contact });
    void FullPass(object history, double? rcsThrust = null, bool onRails = false, bool environmentMatches = true)
    {
        object PassSample(double time, double altitude, double radialSpeed, double speed = 200) =>
            rcsThrust.HasValue
                ? DiagnosticSample(time, altitude, radialSpeed, speed, rcsThrust.Value, onRails, environmentMatches)
                : Sample(time, altitude, radialSpeed, speed);
        Observe(history, PassSample(10, 110, -10));
        Observe(history, PassSample(12, 90, -10));
        Observe(history, PassSample(15, 50, 0));
        Observe(history, PassSample(18, 90, 10, 150));
        Observe(history, PassSample(20, 110, 10, 150));
    }
    Dictionary<string, object?> Fields(object history) =>
        ((IEnumerable)Call("BuildAerobrakeLogFields", Get(history, "Completed"))!)
            .Cast<object>().ToDictionary(field => (string)Get(field, "Item1")!, field => Get(field, "Item2"));
    object h = History();
    Observe(h, Sample(10, 110, -10));
    Check(Get(h, "Completed") == null, "Outside atmosphere alone cannot complete a pass");
    Observe(h, Sample(12, 90, -10));
    object active = Get(h, "Active")!;
    Check(active != null && Get(h, "Completed") == null, "Inbound crossing starts but does not complete tracking");
    ((IDictionary)Get(h, "Predictions")!)[body] = New("AerobrakePrediction", encounter, estimate, 99.0, 500.0, 2, 1.0, "changed");
    Check(ReferenceEquals(Get(active!, "Prediction"), prediction), "Entry freezes prediction independently of later display changes");
    Observe(h, Sample(15, 50, 0));
    Observe(h, Sample(18, 90, 10, 150));
    Observe(h, Sample(20, 110, 10, 150));
    object completed = Get(h, "Completed")!;
    Check(completed != null && Get(h, "Active") == null, "Outbound exit completes the observed pass");
    Check((double)Get(Get(completed!, "Pass")!, "EntryTime")! == 11
        && (double)Get(completed!, "ExitTime")! == 19, "Atmosphere boundary times interpolate correctly");
    Observe(h, Sample(20, 110, 10, 150));
    Check(ReferenceEquals(Get(h, "Completed"), completed), "Paused/duplicate samples do not create new completions");
    Check((double)Get(Get(completed!, "Pass")!, "ClosestAltitude")! == 50
        && (double)Get(Get(completed!, "Pass")!, "PeakDynamicPressure")! == 123.5,
        "Observed closest approach and pressure peak are retained");

    object noPrediction = History(false);
    FullPass(noPrediction);
    Check(Get(noPrediction, "Completed") == null, "No pre-entry prediction means no loggable encounter");
    object inside = History();
    Observe(inside, Sample(12, 90, -10));
    Observe(inside, Sample(20, 110, 10));
    Check(Get(inside, "Completed") == null, "Starting inside atmosphere cannot fabricate a full pass");
    object skipped = History();
    Observe(skipped, Sample(10, 110, -10));
    Observe(skipped, Sample(20, 110, 10));
    Check(Get(skipped, "Completed") == null, "A pass skipped entirely between samples is not fabricated");
    object contactHistory = History();
    Observe(contactHistory, Sample(10, 110, -10));
    Observe(contactHistory, Sample(12, 90, -10));
    Observe(contactHistory, Sample(15, 0, 0), true);
    Observe(contactHistory, Sample(20, 110, 10));
    Check(Get(contactHistory, "Completed") == null && Get(contactHistory, "Active") == null,
        "Surface contact discards unfinished tracking");
    object discontinuity = History();
    Observe(discontinuity, Sample(10, 110, -10));
    Observe(discontinuity, Sample(12, 90, -10));
    Observe(discontinuity, Sample(14, 110, -10));
    Observe(discontinuity, Sample(16, 90, -10));
    Observe(discontinuity, Sample(20, 110, 10));
    Check(Get(discontinuity, "Completed") == null && Get(discontinuity, "Active") == null,
        "An invalid inward exit cannot be combined with a later pass");
    object changedBody = History();
    Observe(changedBody, Sample(10, 110, -10));
    Observe(changedBody, Sample(12, 90, -10));
    Observe(changedBody, Sample(20, 110, 10, sampleBody: Empty(body.GetType())));
    Check(Get(changedBody, "Completed") == null, "Changing bodies cannot finish another body's pass");
    Check(((IDictionary)Get(changedBody, "Predictions")!).Contains(body),
        "SOI changes retain displayed estimates for upcoming bodies");
    object throughSpace = History();
    throughSpace.GetType().GetMethod("ResetSamples")!.Invoke(throughSpace, null);
    FullPass(throughSpace);
    Check(Get(throughSpace, "Completed") != null, "An estimate survives travel through atmosphere-less space");
    h.GetType().GetMethod("DiscardUnfinished")!.Invoke(h, null);
    Check(ReferenceEquals(Get(h, "Completed"), completed) && Get(h, "Previous") == null,
        "Switching away preserves completed results but discards unfinished sampling");
    Observe(h, Sample(30, 110, -10));
    Observe(h, Sample(5, 110, -10));
    Check(Get(h, "Completed") == null, "Time rewind invalidates completed in-memory history");

    object nozzleState = Activator.CreateInstance(ksa.GetType("KSA.RocketNozzleState", true)!)!;
    object performance = Activator.CreateInstance(ksa.GetType("KSA.RocketPerformance", true)!)!;
    void Set(object target, string name, object value) => target.GetType().GetField(name, instanceFlags)!.SetValue(target, value);
    Set(performance, "MassFlowRate", 2f);
    Set(performance, "EffectiveExhaustVelocity", 100f);
    Set(nozzleState, "Performance", performance);
    Set(nozzleState, "ThrustDirectionVehicleAsmb",
        Activator.CreateInstance(numerics.GetType("Brutal.Numerics.float3", true)!, 1f, 0f, 0f)!);
    Set(nozzleState, "ThrustFraction", 0.5f);
    Set(nozzleState, "AverageThrustFraction", 0.125f);
    Set(nozzleState, "DutyCycle", 0.25f);
    Set(nozzleState, "ThrustTime", 1.0);
    object nozzleLoads = Call("GetAerobrakeNozzleLoads", nozzleState)!;
    Check((double)Get(Get(nozzleLoads, "Item2")!, "X")! == 200
        && (double)Get(Get(nozzleLoads, "Item3")!, "X")! == 50
        && (double)Get(nozzleLoads, "Item4")! == 0.5,
        "Nozzle work uses duty cycle without counting chamber-pressure throttle twice");
    Set(nozzleState, "ThrustTime", 0.0);
    nozzleLoads = Call("GetAerobrakeNozzleLoads", nozzleState)!;
    Check((double)Get(Get(nozzleLoads, "Item2")!, "X")! == 0
        && (double)Get(Get(nozzleLoads, "Item3")!, "X")! == 50,
        "Expired pulse has no endpoint thrust while prior-step duty remains available");
    Set(nozzleState, "DutyCycle", 0f);
    nozzleLoads = Call("GetAerobrakeNozzleLoads", nozzleState)!;
    Check((double)Get(Get(nozzleLoads, "Item1")!, "X")! == 200
        && (double)Get(Get(nozzleLoads, "Item3")!, "X")! == 0
        && (double)Get(nozzleLoads, "Item4")! == 0,
        "Nonzero ungated performance cannot fabricate firing or propellant use");

    object powered = History();
    FullPass(powered, 10);
    var prograde = Fields(powered);
    Check((double)prograde["actual_sampled_thrust_work_j_kg"]! == 20
        && (double)prograde["actual_sampled_rcs_work_j_kg"]! == 20
        && (double)prograde["actual_sampled_engine_work_j_kg"]! == 0,
        "Prograde RCS work is positive and kept separate from main-engine work");
    Check((double)prograde["actual_sampled_rcs_propellant_used_kg"]! == 5
        && (double)prograde["actual_sampled_engine_propellant_used_kg"]! == 0,
        "Sampled RCS propellant use is attributed separately from main engines");
    Check((double)prograde["actual_loss_plus_sampled_thrust_work_j_kg"]!
            == (double)prograde["actual_energy_lost_j_kg"]! + 20
        && (double)prograde["x_energy_loss_error_after_thrust_work_j_kg"]!
            == (double)prograde["x_energy_loss_error_j_kg"]! - 20,
        "Removing positive thrust work increases inferred non-thrust loss with the correct sign");
    Check((double)prograde["actual_sampled_measured_nongrav_work_j_kg"]! == -40
        && (double)prograde["actual_energy_balance_residual_j_kg"]!
            == -(double)prograde["actual_energy_lost_j_kg"]! + 40,
        "Measured nongravitational work and energy-closure residual retain their signs");
    double expectedObservedPathWork = 8 * 123.5 * 0.1 * 200 / (1 + 123.5 * 0.1 * 0.02 / 200);
    Check(Math.Abs((double)prograde["x_sampled_drag_work_on_observed_path_j_kg"]! - expectedObservedPathWork) < 1e-8
        && (double)prograde["x_at_closest_frozen_cda_m2"]! == 100,
        "Frozen drag model is integrated along observed samples with its original saturation and mass");
    Check((double)prograde["x_q_weighted_airflow_axis_angle_deg"]! == 0
        && Math.Abs((double)prograde["y_q_weighted_airflow_axis_angle_deg"]! - 90) < 1e-8
        && prograde["z_sampled_drag_work_on_observed_path_j_kg"] == null,
        "Airflow alignment respects signed axes and disabled axes remain blank");
    Check((double)prograde["closest_diagnostic_game_seconds"]! == 15
        && (double)prograde["peak_q_diagnostic_game_seconds"]! == 12
        && (double)prograde["closest_nominal_net_nozzle_thrust_body_n_x"]! == 1000
        && (double)prograde["closest_average_thrust_body_n_x"]! == 10,
        "Closest/peak-pressure snapshots distinguish nominal from duty-weighted thrust");
    object retrogradeHistory = History();
    FullPass(retrogradeHistory, -10);
    var retrograde = Fields(retrogradeHistory);
    Check((double)retrograde["actual_sampled_rcs_work_j_kg"]! == -20,
        "Retrograde RCS work is negative, not mistaken for prograde assistance");
    object balancedHistory = History();
    FullPass(balancedHistory, 0);
    var balanced = Fields(balancedHistory);
    Check((double)balanced["actual_sampled_rcs_work_j_kg"]! == 0
        && (double)balanced["actual_sampled_rcs_propellant_used_kg"]! == 5,
        "Balanced attitude thrusters can consume propellant with zero net translational work");
    object railsHistory = History(), wrongEnvironment = History();
    FullPass(railsHistory, 10, onRails: true);
    FullPass(wrongEnvironment, 10, environmentMatches: false);
    var rails = Fields(railsHistory);
    Check((double)rails["diagnostics_coverage_s"]! == 0
        && rails["actual_sampled_thrust_work_j_kg"] == null
        && Fields(wrongEnvironment)["actual_sampled_rcs_propellant_used_kg"] == null,
        "On-rails or mismatched-environment measurements do not fabricate integrated diagnostics");

    object RcsInput(bool enabled, double propellant = 100, double cdAOverMass = 0.1, object? table = null)
    {
        object input = New("AerobrakeAxisInput", true, cdAOverMass, 1000.0, table);
        input.GetType().GetProperty("EstimateRcsUse")!.SetValue(input, enabled);
        input.GetType().GetProperty("RcsPropellantMass")!.SetValue(input, propellant);
        return input;
    }
    double InputValue(object input, string method, params object[] values) =>
        (double)input.GetType().GetMethod(method)!.Invoke(input, values)!;
    object moderateInput = RcsInput(true);
    Check(InputValue(moderateInput, "MassAt", 3000.0) == 985.75
        && InputValue(moderateInput, "CdAOverMassAt", 50.0, 200.0, 3000.0) > 0.1,
        "Enabled RCS retains the former Moderate mass-loss rate and increases drag acceleration");
    Check(InputValue(moderateInput, "MassAt", 1e8) == 900
        && InputValue(moderateInput, "MassAt", 2e8) == 900
        && InputValue(RcsInput(true, propellant: 0), "CdAOverMassAt", 50.0, 200.0, 3000.0) == 0.1,
        "RCS consumption stops at available propellant and empty tanks preserve dry mass");
    bool RunsOut(object input, double seconds) => (bool)input.GetType().GetMethod("RcsRunsOutBy")!.Invoke(input, new object[] { seconds })!;
    Check(!RunsOut(RcsInput(true, propellant: 100), 0)
        && RunsOut(RcsInput(true, propellant: 100), 1e8)
        && !RunsOut(RcsInput(false, propellant: 0), 1e8),
        "RCS run-out warning fires only when the pass consumes all propellant with RCS estimation enabled");
    object constantTable = New("AerobrakeSurfaceDragTable", new double[,] { { 100, 100 }, { 100, 100 } }, 100.0);
    object tableInput = RcsInput(true, cdAOverMass: double.NaN, table: constantTable);
    Check(Math.Abs(InputValue(tableInput, "CdAOverMassAt", 50.0, 200.0, 3000.0)
            - InputValue(moderateInput, "CdAOverMassAt", 50.0, 200.0, 3000.0)) < 1e-15,
        "Mesh tables and fallback CdA use the same evolving mass without altering CdA");

    object simulationAtmosphere = Empty(atmosphere.GetType());
    Set(simulationAtmosphere, "Height", 300000.0);
    Set(simulationAtmosphere, "_radius", 1e6);
    Set(simulationAtmosphere, "_surfaceGravity", 1.0);
    Set(simulationAtmosphere, "_specificGasConstant", 300.0);
    Set(simulationAtmosphere, "_layerGeopotential", new[] { 0.0 });
    Set(simulationAtmosphere, "_layerTemperature", new[] { 300.0 });
    Set(simulationAtmosphere, "_layerPressure", new[] { 0.9 });
    Set(simulationAtmosphere, "_layerLapseRate", new[] { 0.0 });
    object Simulate(object input, double periapsisAltitude = 50000) => Call("SimulateAerobrakePass", simulationAtmosphere,
        1e12, 1e6, 1050000.0 * 1500, periapsisAltitude, input, 0.0, 0.02, 0.01)!;
    object baselinePass = Simulate(New("AerobrakeAxisInput", true, 0.0005, 1000.0, null));
    object nonePass = Simulate(RcsInput(false, cdAOverMass: 0.0005));
    object moderatePass = Simulate(RcsInput(true, cdAOverMass: 0.0005));
    Check(nonePass.Equals(baselinePass) && (bool)Get(nonePass, "Completed")!,
        "RCS off preserves the complete original constant-mass trajectory");
    Check((bool)Get(moderatePass, "Completed")!
        && (double)Get(nonePass, "EnergyLost")! < (double)Get(moderatePass, "EnergyLost")!,
        "Enabling RCS changes the integrated trajectory and increases braking in a controlled pass");

    object PlannedEncounter(double height, bool currentBody = true) => New("CelestialEncounter", body, "Earth", Time(100),
        1e6 + height, height, 1500.0, 0.5 * 1500 * 1500 - 1e12 / (1e6 + height), 0.0, currentBody, false);
    float originalSliderHeight = (float)StaticField("aerobrakePeriapsisHeightKm").GetValue(null)!;
    object preciseEncounter = PlannedEncounter(50000.123456789);
    StaticField("aerobrakePeriapsisHeightKm").SetValue(null, 60f);
    StaticField("aerobrakeUseOrbitPeriapsis").SetValue(null, false);
    double trialHeight = (double)Call("GetAerobrakePeriapsisAltitude", preciseEncounter)!;
    object trialPass = Simulate(RcsInput(false, cdAOverMass: 0.0005), trialHeight);
    StaticField("aerobrakeUseOrbitPeriapsis").SetValue(null, true);
    double realtimeHeight = (double)Call("GetAerobrakePeriapsisAltitude", preciseEncounter)!;
    object realtimePass = Simulate(RcsInput(false, cdAOverMass: 0.0005), realtimeHeight);
    Check(trialHeight == 60000 && realtimeHeight == 50000.123456789
        && (bool)Get(trialPass, "Completed")! && (bool)Get(realtimePass, "Completed")!
        && (double)Get(trialPass, "EnergyLost")! != (double)Get(realtimePass, "EnergyLost")!,
        "Trial/realtime modes integrate different source heights and retain orbit periapsis double precision");
    Check((double)Call("GetAerobrakePeriapsisAltitude", PlannedEncounter(65000.987654321, currentBody: false))! == 65000.987654321,
        "Realtime follows each encounter's own periapsis, including future bodies, rather than a shared slider height");
    double impactHeight = (double)Call("GetAerobrakePeriapsisAltitude", PlannedEncounter(-250.123))!;
    Check(impactHeight == -250.123 && (bool)Get(Simulate(RcsInput(false, cdAOverMass: 0.0005), impactHeight), "Impacted")!,
        "Realtime preserves below-surface periapsis and models an impact instead of clamping to the slider minimum");
    double highHeight = (double)Call("GetAerobrakePeriapsisAltitude", PlannedEncounter(400000))!;
    object highPass = Simulate(RcsInput(false, cdAOverMass: 0.0005), highHeight);
    Check(highHeight == 400000 && !(bool)Get(highPass, "Completed")! && (double)Get(highPass, "Duration")! == 0,
        "Realtime retains above-atmosphere periapsis without fabricating an atmospheric pass");
    var refinements = (IDictionary)StaticField("refinedAerobrakeEstimates").GetValue(null)!;
    refinements[0] = estimate;
    Check(!(bool)Call("TryGetCurrentRefinedAerobrakeEstimate", 0, encounter, 50.0,
            inputs, 0.00007, 0.02, grid, null)! && !refinements.Contains(0),
        "Switching height source invalidates the cached estimate even when the numeric height is unchanged");
    StaticField("aerobrakeUseOrbitPeriapsis").SetValue(null, false);
    Check((double)Call("GetAerobrakePeriapsisAltitude", preciseEncounter)! == 60000,
        "Returning to trial mode restores the retained slider height");
    StaticField("aerobrakePeriapsisHeightKm").SetValue(null, originalSliderHeight);

    Set(simulationAtmosphere, "_layerPressure", new[] { 0.0 });
    Check(Simulate(RcsInput(false, cdAOverMass: 0.0005)).Equals(Simulate(RcsInput(true, cdAOverMass: 0.0005))),
        "Fuel loss alone adds no thrust or orbital-energy change in the absence of aerodynamic force");

    Array rcsInputs = (Array)inputs.Clone();
    rcsInputs.SetValue(moderateInput, 0);
    object rcsEstimate = New("RefinedAerobrakeEstimate", body, atmosphere, 1e8, 1000.0, Time(100),
        50.0, -70000.0, 200000.0, 0.00007, 0.02, grid, new[] { 1, -1, 0 }, rcsInputs, axes);
    rcsEstimate.GetType().GetProperty("UsesOrbitPeriapsis")!.SetValue(rcsEstimate, true);
    object rcsPrediction = New("AerobrakePrediction", encounter, rcsEstimate, 1.0, 1000.0, 5, 20.0, "test drag");
    object rcsHistory = History(false);
    ((IDictionary)Get(rcsHistory, "Predictions")!)[body] = rcsPrediction;
    StaticField("aerobrakeUseOrbitPeriapsis").SetValue(null, true);
    StaticField("aerobrakeEstimateRcsUse").SetValue(null, true);
    Observe(rcsHistory, DiagnosticSample(10, 110, -10, 200, 0, false, true));
    Observe(rcsHistory, DiagnosticSample(12, 90, -10, 200, 0, false, true));
    StaticField("aerobrakeUseOrbitPeriapsis").SetValue(null, false);
    StaticField("aerobrakeEstimateRcsUse").SetValue(null, false);
    ((IDictionary)Get(rcsHistory, "Predictions")!)[body] = prediction;
    Observe(rcsHistory, DiagnosticSample(15, 50, 0, 200, 0, false, true));
    Observe(rcsHistory, DiagnosticSample(18, 90, 10, 150, 0, false, true));
    Observe(rcsHistory, DiagnosticSample(20, 110, 10, 150, 0, false, true));
    var rcsData = Fields(rcsHistory);
    Check((string)rcsData["x_rcs_use"]! == "Moderate"
        && Math.Abs((double)rcsData["x_predicted_rcs_propellant_used_kg"]! - 0.1425) < 1e-12
        && Math.Abs((double)rcsData["x_predicted_final_mass_kg"]! - 999.8575) < 1e-12,
        "Completed logs retain the enabled RCS rate and predicted consumption after the toggle is turned off");
    Check((string)rcsData["prediction_height_source"]! == "realtime_orbit"
        && (double)rcsData["prediction_chosen_periapsis_m"]! == 50,
        "Completed logs preserve the frozen realtime height source after switching back to trial mode");
    Check((double)rcsData["x_at_closest_frozen_cda_m2"]! == 100
        && (double)rcsData["x_sampled_drag_work_on_observed_path_j_kg"]!
            > (double)prograde["x_sampled_drag_work_on_observed_path_j_kg"]!,
        "Observed-path diagnostics apply the frozen mass loss without falsely increasing the frozen CdA");
    StaticField("aerobrakeEstimateRcsUse").SetValue(null, false);

    object Lift(object sample) => Call("GetAerobrakeLiftDiagnostic", sample)!;
    object dragLift = Lift(LiftSample(0, 60, -10, 0.01, -0.2));
    Check(Math.Abs((double)Get(dragLift, "RawOutward")!) < 1e-12
        && Math.Abs((double)Get(dragLift, "RawNormal")!) < 1e-12,
        "Descending pure drag is not misclassified as outward lift despite positive radial acceleration");
    object liftBefore = LiftSample(0, 60, -10, 0.1, 0.005);
    object liftClosest = LiftSample(10, 50, 0, 0.1, 0);
    object liftAfter = LiftSample(20, 60, 10, 0.1, -0.005);
    object outwardLift = Lift(liftBefore);
    Check((double)Get(outwardLift, "RawOutward")! > 0
        && (double)Get(Lift(LiftSample(0, 60, -10, -0.1, -0.005)), "RawOutward")! < 0
        && (double)Get(Lift(LiftSample(0, 60, -10, 0, 0, 0.2)), "RawNormal")! > 0,
        "Outward, inward and orbit-normal side-force projections retain their signs");
    object thrustLift = Lift(LiftSample(0, 60, -10, 0.1, 0.005, thrustX: 100, thrustY: 5, flow: 0.5));
    Check((double)Get(thrustLift, "RawOutward")! > 0
        && Math.Abs((double)Get(thrustLift, "SubtractedOutward")!) < 1e-12
        && !(bool)Get(thrustLift, "NoSampledThrust")!
        && !(bool)Get(Lift(LiftSample(0, 60, -10, 0.1, 0.005, flow: 0.5)), "NoSampledThrust")!,
        "Average-thrust subtraction is separate from raw lift and fuel flow flags balanced RCS activity");
    double Periapsis(double radial, double tangential)
    {
        double energy = 0.5 * (radial * radial + tangential * tangential) - 1e8 / 1060;
        double h2 = 1060 * 1060 * tangential * tangential;
        return h2 / (1e8 * (1 + Math.Sqrt(1 + 2 * energy * h2 / 1e16)));
    }
    const double kick = 0.001;
    double finiteDifference = (Periapsis(-10 + 0.1 * kick, 200 + 0.005 * kick)
        - Periapsis(-10 - 0.1 * kick, 200 - 0.005 * kick)) / (2 * kick);
    double periapsisRate = (double)Call("ComputeAerobrakePeriapsisRate", liftBefore, Vector(0.1, 0.005))!;
    Check(periapsisRate > 0 && Math.Abs(periapsisRate - finiteDifference) < 1e-7
        && (double)Get(Lift(liftAfter), "SidePeriapsisRate")! < 0,
        "Analytic periapsis rate matches velocity kicks and captures opposite inbound/outbound effects");
    object circularLift = Lift(LiftSample(0, 60, 0, 0.1, 0, speed: Math.Sqrt(1e8 / 1060)));
    Check(Get(circularLift, "TotalPeriapsisRate") == null
        && Call("GetAerobrakeLiftDiagnostic", LiftSample(0, 60, -10, 0.1, 0, onRails: true)) == null
        && Call("GetAerobrakeLiftDiagnostic", LiftSample(0, 60, -10, 0.1, 0, environmentMatches: false)) == null
        && Call("GetAerobrakeLiftDiagnostic", LiftSample(0, 60, -10, 0.1, 0, speed: 0)) == null
        && Call("GetAerobrakeLiftDiagnostic", Sample(0, 60, -10)) == null,
        "Circular periapsis derivatives and missing, radial, on-rails or wrong-body diagnostics stay unavailable");
    void IncludeLift(object tracking, object previous, object current, bool closest = false) =>
        tracking.GetType().GetMethod("Include")!.Invoke(tracking, new[] { previous, current, closest });
    object liftTracking = New("AerobrakeLiftTracking");
    IncludeLift(liftTracking, liftBefore, liftClosest, true);
    double inboundChange = (double)Get(liftTracking, "SidePeriapsisChangeToClosest")!;
    IncludeLift(liftTracking, liftClosest, liftAfter);
    Check(inboundChange > 0 && (double)Get(liftTracking, "SidePeriapsisChangeToClosest")! == inboundChange
        && Math.Abs((double)Get(liftTracking, "SidePeriapsisChange")!) < 1e-9
        && (double)Get(liftTracking, "PeriapsisCoverageToClosest")! == 10
        && (double)Get(liftTracking, "QuietPeriapsisCoverageSeconds")! == 20,
        "Inbound periapsis contributions survive cancellation by outbound side forces");
    object missingTracking = New("AerobrakeLiftTracking");
    IncludeLift(missingTracking, Sample(0, 60, -10), liftClosest, true);
    Check((double)Get(missingTracking, "CoverageSeconds")! == 0,
        "Missing interval endpoints reduce diagnostic coverage rather than synthesizing force");
    int traceLimit = (int)StaticField("AerobrakeLiftSampleLimit").GetValue(null)!;
    object cappedTracking = New("AerobrakeLiftTracking");
    object previousLift = liftBefore;
    for (int i = 1; i <= traceLimit + 2; i++)
    {
        object next = LiftSample(i * 5, 60, -10, 0.1, 0.005);
        IncludeLift(cappedTracking, previousLift, next);
        previousLift = next;
    }
    cappedTracking.GetType().GetMethod("Finish")!.Invoke(cappedTracking, new[] { previousLift });
    var cappedSamples = (IList)Get(cappedTracking, "Samples")!;
    Check((bool)Get(cappedTracking, "TraceCapped")! && cappedSamples.Count == traceLimit + 1
        && (double)Get(cappedSamples[cappedSamples.Count - 1]!, "Time")! == (traceLimit + 2) * 5
        && (double)Get(cappedTracking, "CoverageSeconds")! == (traceLimit + 2) * 5,
        "Trace storage is bounded, preserves the final endpoint and keeps integrating every observed interval");

    var histories = (IDictionary)StaticField("aerobrakeHistories").GetValue(null)!;
    object vehicle = Empty(ksa.GetType("KSA.Vehicle", true)!);
    object savedHistory = History();
    FullPass(savedHistory);
    histories[vehicle] = savedHistory;
    StaticField("selectedVesselObject").SetValue(null, vehicle);
    Call("ClearVesselEncounterCaches");
    Check(Get(savedHistory, "Completed") != null, "Manual cache clearing preserves completed telemetry");
    Call("ResetAerobrakeTracking", false);
    Check(Get(savedHistory, "Completed") != null && Get(savedHistory, "Previous") == null,
        "Vehicle-switch reset preserves completed telemetry");

    string directory = Path.Combine(Path.GetTempPath(), "CompendiumAerobrakeTests-" + Guid.NewGuid().ToString("N"));
    string logs = Path.Combine(directory, "Logs"), csv = Path.Combine(logs, "aerobrake-encounters-v7.csv");
    string liftCsv = Path.Combine(logs, "aerobrake-lift-samples-v1.csv");
    string[] legacyCsvs =
    {
        Path.Combine(logs, "aerobrake-encounters.csv"),
        Path.Combine(logs, "aerobrake-encounters-v2.csv"),
        Path.Combine(logs, "aerobrake-encounters-v3.csv"),
        Path.Combine(logs, "aerobrake-encounters-v4.csv")
    };
    CultureInfo originalCulture = CultureInfo.CurrentCulture;
    try
    {
        StaticField("dllDir").SetValue(null, directory);
        Call("SaveCompletedAerobrakePass", History(false));
        Check(!Directory.Exists(directory), "Saving without a completed pass creates no file or directory");
        Directory.CreateDirectory(logs);
        const string legacyContent = "original,flight,records\n";
        foreach (string legacy in legacyCsvs) File.WriteAllText(legacy, legacyContent);
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
        Call("SaveCompletedAerobrakePass", savedHistory);
        Call("SaveCompletedAerobrakePass", savedHistory);
        Check(File.Exists(csv) && File.ReadAllLines(csv).Length == 3, "Each save appends exactly one physical CSV row");
        Check(legacyCsvs.All(legacy => File.ReadAllText(legacy) == legacyContent),
            "Schema v7 saves preserve original, v2, v3 and v4 flight records");
        using (var parser = new TextFieldParser(csv))
        {
            parser.TrimWhiteSpace = false;
            parser.SetDelimiters(",");
            string[] header = parser.ReadFields()!, row = parser.ReadFields()!, second = parser.ReadFields()!;
            var data = header.Zip(row).ToDictionary(pair => pair.First, pair => pair.Second);
            Check(row.Length == header.Length && second.Length == header.Length, "CSV rows match their complete schema");
            Check(header.Distinct().Count() == header.Length && data["log_schema_version"] == "7",
                "Diagnostic columns have unique names and an explicit schema version");
            Check(data["prediction_height_source"] == "trial_slider",
                "CSV records trial-mode predictions explicitly");
            Check(data["system"] == "System,\"A\" " && data["vehicle"] == "Ship,\"B\"  ",
                "CSV escapes commas and quotes while removing embedded line breaks");
            Check(data["x_predicted_energy_lost_j_kg"] == "10000.25"
                && data["y_predicted_energy_lost_j_kg"] == "" && data["z_direction"] == "off",
                "CSV uses invariant decimals and leaves incomplete/off-axis losses blank");
            Check(data["actual_sampled_thrust_work_j_kg"] == ""
                && data["closest_average_rcs_thrust_body_n_x"] == "" && data["diagnostics_coverage_s"] == "0",
                "Missing diagnostics are blank rather than zero-shaped thrust corrections");
            Check(data["x_rcs_use"] == "None" && data["x_predicted_rcs_propellant_used_kg"] == "0"
                && data["x_predicted_final_mass_kg"] == "1000"
                && data["y_predicted_final_mass_kg"] == "" && data["z_rcs_use"] == "",
                "CSV identifies constant-mass predictions and leaves unfinished/off-axis RCS outcomes blank");
            // Both samples are at the same radius, so their kinetic-energy difference is exact.
            double expectedLoss = 0.5 * (200 * 200 - 150 * 150);
            Check(double.Parse(data["actual_energy_lost_j_kg"], CultureInfo.InvariantCulture) == expectedLoss
                && double.Parse(data["x_energy_loss_error_j_kg"], CultureInfo.InvariantCulture) == 10000.25 - expectedLoss,
                "Logged loss and predicted-minus-actual error use specific orbital energy");
            Check(data["lift_coverage_s"] == "0" && data["lift_raw_side_periapsis_change_m"] == ""
                && data["closest_lift_raw_outward_m_s2"] == "" && !File.Exists(liftCsv),
                "Unavailable lift diagnostics stay blank and create no fabricated companion samples");
        }
        List<Dictionary<string, string>> ReadCsv(string path)
        {
            using var parser = new TextFieldParser(path);
            parser.TrimWhiteSpace = false;
            parser.SetDelimiters(",");
            string[] header = parser.ReadFields()!;
            var rows = new List<Dictionary<string, string>>();
            while (!parser.EndOfData)
            {
                string[] row = parser.ReadFields()!;
                if (row.Length != header.Length) throw new Exception("Inconsistent CSV row width: " + path);
                rows.Add(header.Zip(row).ToDictionary(pair => pair.First, pair => pair.Second));
            }
            return rows;
        }
        Call("SaveCompletedAerobrakePass", rcsHistory);
        var liftRows = ReadCsv(liftCsv);
        var summaryRows = ReadCsv(csv);
        Check(liftRows.Count == 3 && liftRows.Select(row => row["game_seconds"]).SequenceEqual(new[] { "10", "15", "20" })
            && liftRows.All(row => row["record_id"] == summaryRows[^1]["record_id"])
            && summaryRows[^1]["lift_trace_samples"] == "3",
            "Companion samples are decimated to five seconds, retain endpoints and share the summary record ID");
        Call("SaveCompletedAerobrakePass", rcsHistory);
        liftRows = ReadCsv(liftCsv);
        summaryRows = ReadCsv(csv);
        Check(liftRows.Count == 6 && liftRows.Select(row => row["record_id"]).Distinct().Count() == 2
            && summaryRows[^1]["record_id"] != summaryRows[^2]["record_id"]
            && liftRows.Skip(3).All(row => row["record_id"] == summaryRows[^1]["record_id"]),
            "Repeated saves append separately linked summary/sample records");
        string preservedSummary = File.ReadAllText(csv);
        using (var lockedSummary = new FileStream(csv, FileMode.Open, FileAccess.Read, FileShare.Read))
            Call("SaveCompletedAerobrakePass", rcsHistory);
        Check(File.ReadAllText(csv) == preservedSummary && ReadCsv(liftCsv).Count == 9
            && ((string)Get(rcsHistory, "Message")!).StartsWith("Failed to save")
            && ((string)Get(rcsHistory, "Message")!).Contains("partial write"),
            "A failure after companion append explicitly warns about partial writes instead of claiming success");
        File.WriteAllText(liftCsv, "incompatible,lift,header\n");
        Call("SaveCompletedAerobrakePass", rcsHistory);
        Check(File.ReadAllText(csv) == preservedSummary && File.ReadAllLines(liftCsv).Length == 1
            && ((string)Get(rcsHistory, "Message")!).StartsWith("Failed to save"),
            "Both headers are checked before either log is appended");
        File.WriteAllText(csv, "old,incompatible,header\n");
        Call("SaveCompletedAerobrakePass", savedHistory);
        Check(File.ReadAllLines(csv).Length == 1
            && ((string)Get(savedHistory, "Message")!).StartsWith("Failed to save"),
            "Incompatible existing logs are preserved and report an explicit failure");
        File.WriteAllText(csv, "\uFEFF");
        Call("SaveCompletedAerobrakePass", savedHistory);
        Check(File.ReadAllBytes(csv).Length == 3 && ((string)Get(savedHistory, "Message")!).StartsWith("Failed to save"),
            "A BOM-only damaged header reports a recoverable save failure and is preserved");
        Call("ResetVesselEncounterState");
        Check(histories.Count == 0, "Save-load reset clears in-memory histories");
        Check(File.Exists(csv), "Save-load reset never deletes the permanent log");
    }
    finally
    {
        CultureInfo.CurrentCulture = originalCulture;
        if (File.Exists(csv)) File.Delete(csv);
        if (File.Exists(liftCsv)) File.Delete(liftCsv);
        foreach (string legacy in legacyCsvs)
            if (File.Exists(legacy)) File.Delete(legacy);
        if (Directory.Exists(logs)) Directory.Delete(logs);
        if (Directory.Exists(directory)) Directory.Delete(directory);
    }
    Console.WriteLine($"All {checks} aerobrake regression checks passed.");
}
