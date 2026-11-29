using Unity.Entities;

namespace Move_The_Taxi
{
  // All verbose output lives here, so call sites need no "if (verbose)". Every method does nothing while the option is off.
  internal static class VerboseLog
  {
    private const uint kVetoReportFrames = 16384;

    private static int s_Requests;
    private static int s_FlagClears;
    private static uint s_LastReport;

    private static bool On => Mod.Settings != null && Mod.Settings.VerboseLogging;

    // Veto passes run every 16 frames and remove ~100 requests each, so they are summed up and reported about once per in-game hour.
    public static void Veto(int requestsRemoved, int requireVehiclesCleared, uint frame)
    {
      if (!On)
        return;
      s_Requests += requestsRemoved;
      s_FlagClears += requireVehiclesCleared;
      if ((s_Requests | s_FlagClears) == 0 || frame - s_LastReport < kVetoReportFrames)
        return;
      Mod.log.Info($"Veto: removed {s_Requests} stand request(s) above the reserve, cleared RequireVehicles {s_FlagClears} time(s), since the last report.");
      s_Requests = 0;
      s_FlagClears = 0;
      s_LastReport = frame;
    }

    public static void Released(Entity taxi, Entity stand, float idleMinutes)
    {
      if (On)
        Mod.log.Info($"Release: taxi {taxi} left stand {stand} after {idleMinutes:F0} idle minute(s), above its reserve.");
    }

    public static void Rebalanced(Entity taxi, Entity fromStand, Entity toStand, int waiting, float distance)
    {
      if (On)
        Mod.log.Info($"Rebalance: taxi {taxi} sent from stand {fromStand} to stand {toStand} ({waiting} waiting, {distance:F0} m).");
    }
  }
}
