using Brutal.Numerics;
using KSA;

namespace Compendium;

// Adds planned burns to a vehicle's FlightComputer plan using the same steps as the game's burn context menu.
// Planning only: the burn is queued for the plan and never executed here.
internal static class FlightComputerBurnPlanner
{
    // True when a burn with this delta-v can be added at time. reason explains why not.
    public static bool CanAddBurn(Vehicle vehicle, UniverseTime time, double3 deltaVVlf, out string reason)
    {
        if (vehicle == null)
        {
            reason = "No controlled vehicle.";
            return false;
        }
        if (!(time > Universe.GetElapsedTime()))
        {
            reason = "Burn time has already passed.";
            return false;
        }
        if (!(deltaVVlf.Length() > 0.0) || !double.IsFinite(deltaVVlf.X) || !double.IsFinite(deltaVVlf.Y) || !double.IsFinite(deltaVVlf.Z))
        {
            reason = "Delta-v is zero or invalid.";
            return false;
        }
        if (vehicle.FlightPlan.TryFindPatch(time) == null)
        {
            reason = "No flight plan patch at burn time.";
            return false;
        }
        if (vehicle.BurnPlan.TryGetBurn(time, out Burn? _))
        {
            reason = "A burn already exists at this time.";
            return false;
        }
        reason = string.Empty;
        return true;
    }

    // Adds the burn to the vehicle's flight computer plan. Returns false (and does nothing) when CanAddBurn fails.
    public static bool TryAddBurn(Vehicle vehicle, UniverseTime time, double3 deltaVVlf, out Burn? burn, out string reason)
    {
        burn = null;
        if (!CanAddBurn(vehicle, time, deltaVVlf, out reason)) return false;

        PatchedConic patch = vehicle.FlightPlan.TryFindPatch(time)!;
        burn = Burn.Create(patch.Orbit.GetPointAt(time), time.Seconds(), deltaVVlf, patch, vehicle);
        InputEvents.BurnUpdateBuffer.Add(new InputEvents.BurnUpdateData
        {
            FlightComputer = vehicle.FlightComputer,
            Burn = burn,
            AddBurn = true
        });
        return true;
    }

    // Remove only the burn created by this planner, even if it has since been moved.
    public static bool TryRemoveBurn(Vehicle vehicle, Burn burn, out string reason)
    {
        if (!ReferenceEquals(vehicle, burn.Vehicle))
        {
            reason = "The planned burn belongs to a different vehicle.";
            return false;
        }
        bool matchingBurnBeforeTracked = false;
        foreach (Burn plannedBurn in vehicle.BurnPlan.Burns)
        {
            if (!ReferenceEquals(plannedBurn, burn))
            {
                matchingBurnBeforeTracked |= plannedBurn.Equals(burn);
                continue;
            }
            // The game's removal uses Burn.Equals rather than reference identity.
            if (matchingBurnBeforeTracked)
            {
                reason = "Another burn matches the planned burn; remove it in the flight computer.";
                return false;
            }
            InputEvents.BurnUpdateBuffer.Add(new InputEvents.BurnUpdateData
            {
                FlightComputer = vehicle.FlightComputer,
                Burn = burn,
                DeleteBurn = true
            });
            break;
        }
        reason = string.Empty;
        return true;
    }
}
