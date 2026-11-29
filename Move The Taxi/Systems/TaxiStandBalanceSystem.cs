using System.Collections.Generic;
using Colossal.Serialization.Entities;
using Game;
using Game.Areas;
using Game.Common;
using Game.Net;
using Game.Objects;
using Game.Pathfind;
using Game.Prefabs;
using Game.Routes;
using Game.Simulation;
using Game.Tools;
using Game.Vehicles;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace Move_The_Taxi
{
  // Runs right after vanilla TaxiStandSystem (which stays enabled) and only works on vanilla's output:
  // caps the starved-stand retry delay (A1), releases idle taxis above a stand's reserve (B), and moves long-idle
  // taxis to starved stands (A3). The idle reserve (A2) is TaxiStandRequestVetoSystem.
  // See research/taxi-stands-and-queues.md and research/robustness-audit-and-additive-design.md.
  // Main thread on purpose: one pass over the stands per 256 frames.
  public partial class TaxiStandBalanceSystem : GameSystemBase
  {
    private const int kTickFrames = 256;

    public static bool s_ReleaseNow;

    private SimulationSystem m_SimulationSystem;
    private TimeSystem m_TimeSystem;
    private EndFrameBarrier m_EndFrameBarrier;
    private EntityQuery m_StandQuery;
    private EntityQuery m_RequestQuery;

    private Dictionary<Entity, uint> m_StoppedSince = new Dictionary<Entity, uint>();
    private Dictionary<Entity, uint> m_StoppedSinceNext = new Dictionary<Entity, uint>();
    private readonly Dictionary<Entity, uint> m_HoldRequestsUntil = new Dictionary<Entity, uint>();
    private readonly List<Entity> m_TimedOut = new List<Entity>();
    private readonly List<Entity> m_Expired = new List<Entity>();
    private readonly List<Donor> m_Donors = new List<Donor>();
    private readonly List<Starved> m_Starved = new List<Starved>();
    private readonly Dictionary<Entity, int> m_StandTaxis = new Dictionary<Entity, int>();
    private readonly Dictionary<Entity, bool> m_BayByLane = new Dictionary<Entity, bool>();

    // Measured frames per displayed in-game day; other mods (e.g. Realistic Trips) change the day length.
    private float m_FramesPerDay = TimeSystem.kTicksPerDay;
    private uint m_LastFrame;
    private float m_LastTime = -1f;
    private uint m_SumFrames;
    private float m_SumTime;
    private float FramesPerMinute => m_FramesPerDay / 1440f;

    // How long a stand that gave a taxi away does not ask for a new one.
    private const float kHoldRequestMinutes = 23f;

    // Rebalance reach in metres: this far once a taxi times out, plus this much per further in-game minute idle
    // (so 1.5 km at the timeout, 4.5 km after another half hour).
    private const float kBaseReach = 1500f;
    private const float kReachPerIdleMinute = 100f;

    private bool m_Failed;

    private struct Donor
    {
      public Entity Taxi, Stand, Depot;
      public uint IdleFrames;
      public float3 Position;
    }

    private struct Starved
    {
      public Entity Stand, Request, District1, District2;
      public int Waiting;
      public float3 Position;
    }

    public override int GetUpdateInterval(SystemUpdatePhase phase) => kTickFrames;

    protected override void OnCreate()
    {
      base.OnCreate();
      m_SimulationSystem = World.GetOrCreateSystemManaged<SimulationSystem>();
      m_TimeSystem = World.GetOrCreateSystemManaged<TimeSystem>();
      m_EndFrameBarrier = World.GetOrCreateSystemManaged<EndFrameBarrier>();
      m_StandQuery = GetEntityQuery(ComponentType.ReadOnly<TaxiStand>(), ComponentType.ReadOnly<Game.Routes.TransportStop>(),
        ComponentType.ReadOnly<WaitingPassengers>(), ComponentType.ReadOnly<RouteVehicle>(), ComponentType.ReadOnly<DispatchedRequest>(),
        ComponentType.Exclude<Temp>(), ComponentType.Exclude<Deleted>());
      m_RequestQuery = GetEntityQuery(ComponentType.ReadWrite<ServiceRequest>(), ComponentType.ReadOnly<TaxiRequest>(), ComponentType.Exclude<Dispatched>(), ComponentType.Exclude<Deleted>());
      RequireForUpdate(m_StandQuery);
    }

    protected override void OnGameLoadingComplete(Purpose purpose, GameMode mode)
    {
      base.OnGameLoadingComplete(purpose, mode);
      m_StoppedSince.Clear();
      m_HoldRequestsUntil.Clear();
      m_BayByLane.Clear();
      m_LastTime = -1f;
      m_SumFrames = 0;
      m_SumTime = 0f;
      m_FramesPerDay = TimeSystem.kTicksPerDay;
      m_Failed = false;
      Enabled = true;
    }

    protected override void OnUpdate()
    {
      if (m_Failed)
        return;
      try
      {
        Tick();
      }
      catch (System.Exception e)
      {
        // Fail open: vanilla was never disabled, so turning ourselves off leaves the vanilla game.
        m_Failed = true;
        Enabled = false;
        TaxiStandRequestVetoSystem veto = World.GetExistingSystemManaged<TaxiStandRequestVetoSystem>();
        if (veto != null)
          veto.Enabled = false;
        Mod.log.Error(e, "Move The Taxi disabled itself after an error; the game runs vanilla taxi stands until restart.");
      }
    }

    private void Tick()
    {
      Setting s = Mod.Settings;
      if (!s.ModEnabled)
      {
        // Timers must not survive a pause: taxis would count as long idle the moment the mod is switched back on.
        m_StoppedSince.Clear();
        m_StoppedSinceNext.Clear();
        m_HoldRequestsUntil.Clear();
        m_LastTime = -1f;
        return;
      }
      uint frame = m_SimulationSystem.frameIndex;
      MeasureDayLength(frame);
      bool releaseNow = s_ReleaseNow;
      s_ReleaseNow = false;

      if (s.CapRetryDelay)
        CapRetryDelay((int)math.clamp(s.MaxRetryMinutes * FramesPerMinute / kTickFrames, 0, 255));

      EntityCommandBuffer ecb = m_EndFrameBarrier.CreateCommandBuffer();
      uint timeout = (uint)(s.IdleTimeoutMinutes * FramesPerMinute);
      int released = 0;
      m_Donors.Clear();
      m_Starved.Clear();
      m_StandTaxis.Clear();

      using (NativeArray<Entity> stands = m_StandQuery.ToEntityArray(Allocator.Temp))
      {
        foreach (Entity stand in stands)
          released += TickStand(stand, s, ecb, frame, timeout, releaseNow);
      }

      Rebalance(ecb, frame, timeout);

      // Holds of deleted stands would otherwise stay until the next load.
      m_Expired.Clear();
      foreach (KeyValuePair<Entity, uint> hold in m_HoldRequestsUntil)
      {
        if ((int)(hold.Value - frame) <= 0)
          m_Expired.Add(hold.Key);
      }
      foreach (Entity stand in m_Expired)
        m_HoldRequestsUntil.Remove(stand);

      // Keep timers only for taxis still idling, so departed or deleted taxis drop out.
      (m_StoppedSince, m_StoppedSinceNext) = (m_StoppedSinceNext, m_StoppedSince);
      m_StoppedSinceNext.Clear();

      if (releaseNow)
        Mod.log.Info($"Release button: released {released} idle taxi(s).");
    }

    // Frames per displayed day = Δframes / ΔnormalizedTime, averaged over about a tenth of an hour of game time.
    private void MeasureDayLength(uint frame)
    {
      float time = m_TimeSystem.normalizedTime;
      uint df = frame - m_LastFrame;
      float dt = time - m_LastTime;
      bool valid = m_LastTime >= 0f && df > 0 && df <= 4 * kTickFrames;
      m_LastFrame = frame;
      m_LastTime = time;
      if (!valid)
        return;
      if (dt < 0f)
        dt += 1f;
      m_SumFrames += df;
      m_SumTime += dt;
      if (m_SumFrames < 16 * kTickFrames)
        return;
      if (m_SumTime > 0f)
      {
        float measured = math.clamp(m_SumFrames / m_SumTime, TimeSystem.kTicksPerDay / 8f, TimeSystem.kTicksPerDay * 16f);
        if (math.abs(measured - m_FramesPerDay) > m_FramesPerDay * 0.05f)
          Mod.log.Info($"Day length measured: {measured:F0} frames (vanilla {TimeSystem.kTicksPerDay}).");
        m_FramesPerDay = measured;
      }
      m_SumFrames = 0;
      m_SumTime = 0f;
    }

    // The idle reserve the stand keeps when nobody waits. Only lowers vanilla's 3 (the veto cannot add requests).
    internal int Reserve(Entity stand, Setting s, out bool hasBay)
    {
      Entity lane = EntityManager.HasComponent<RouteLane>(stand) ? EntityManager.GetComponentData<RouteLane>(stand).m_EndLane : Entity.Null;
      // Keyed by lane entity: a rebuilt road makes a new lane, so a stale answer is never reused.
      if (!m_BayByLane.TryGetValue(lane, out hasBay))
      {
        if (m_BayByLane.Count > 4096)
          m_BayByLane.Clear();
        m_BayByLane[lane] = hasBay = HasBay(lane);
      }
      return TaxiRules.ClampReserve(hasBay ? s.BayStandReserve : s.NoBayStandReserve);
    }

    // The one rule for how many taxis a stand may hold; the veto and the balance system must agree on it.
    internal int MaxTaxis(Entity stand, int waiting, Setting s) => TaxiRules.MaxTaxis(Reserve(stand, s, out _), waiting);

    internal bool IsHeld(Entity stand, uint frame)
    {
      return m_HoldRequestsUntil.TryGetValue(stand, out uint holdUntil) && (int)(holdUntil - frame) > 0;
    }

    // Vanilla CheckVehicles' count without editing the buffer (vanilla's own tick cleans it).
    internal int CountVehicles(Entity stand, DynamicBuffer<RouteVehicle> vehicles)
    {
      int count = 0;
      for (int i = 0; i < vehicles.Length; i++)
      {
        Entity v = vehicles[i].m_Vehicle;
        if (EntityManager.HasComponent<CurrentRoute>(v) && EntityManager.GetComponentData<CurrentRoute>(v).m_Route == stand)
          count++;
      }
      return count;
    }

    private int TickStand(Entity stand, Setting s, EntityCommandBuffer ecb, uint frame, uint timeout, bool releaseNow)
    {
      EntityManager em = EntityManager;
      TaxiStand taxiStand = em.GetComponentData<TaxiStand>(stand);
      WaitingPassengers waiting = em.GetComponentData<WaitingPassengers>(stand);
      int reserve = Reserve(stand, s, out _);
      int maxTaxiCount = TaxiRules.MaxTaxis(reserve, waiting.m_Count);
      DynamicBuffer<RouteVehicle> vehicles = em.GetBuffer<RouteVehicle>(stand, true);
      int count = CountVehicles(stand, vehicles);
      int pendingTaxis = count + em.GetBuffer<DispatchedRequest>(stand, true).Length;

      // A candidate for Rebalance: its open request has failed at least once (the game found no taxi), and either
      // passengers are waiting and it is short of taxis, or it is empty with nothing on the way.
      if (pendingTaxis < maxTaxiCount && (waiting.m_Count > 0 || pendingTaxis == 0)
          && em.HasComponent<ServiceRequest>(taxiStand.m_TaxiRequest) && em.HasComponent<TaxiRequest>(taxiStand.m_TaxiRequest)
          && em.GetComponentData<ServiceRequest>(taxiStand.m_TaxiRequest).m_FailCount > 0)
      {
        TaxiRequest open = em.GetComponentData<TaxiRequest>(taxiStand.m_TaxiRequest);
        m_Starved.Add(new Starved { Stand = stand, Request = taxiStand.m_TaxiRequest, District1 = open.m_District1, District2 = open.m_District2, Waiting = waiting.m_Count, Position = GetPosition(stand) });
      }

      // Fix B: at any stand, release idle taxis beyond its reserve once stopped longer than the timeout (with the bay
      // reserve at vanilla's 3, bay stands never have an excess).
      // Fix A3: at any stand, offer the other timed-out idle taxis to empty stands (Rebalance), keeping at least one here.
      int released = 0;
      int excess = count - reserve;
      int remaining = count;
      m_TimedOut.Clear();
      // Newest assignment first, so the taxi at the front keeps its boarding slot.
      for (int i = vehicles.Length - 1; i >= 0; i--)
      {
        Entity v = vehicles[i].m_Vehicle;
        if (!em.HasComponent<Stopped>(v) || !em.HasComponent<Game.Vehicles.Taxi>(v) || !em.HasComponent<Owner>(v))
          continue;
        Game.Vehicles.Taxi taxi = em.GetComponentData<Game.Vehicles.Taxi>(v);
        const TaxiFlags busy = TaxiFlags.Requested | TaxiFlags.Dispatched | TaxiFlags.Transporting | TaxiFlags.Disembarking | TaxiFlags.Returning;
        if ((taxi.m_State & busy) != 0 || (em.HasBuffer<Passenger>(v) && em.GetBuffer<Passenger>(v, true).Length != 0))
          continue;
        if (!m_StoppedSince.TryGetValue(v, out uint since))
          since = frame;
        // Passengers waiting: nothing leaves, but the idle timer must keep running.
        if (waiting.m_Count != 0)
        {
          m_StoppedSinceNext[v] = since;
          continue;
        }
        bool timedOut = frame - since >= timeout;
        if (excess > 0 && (releaseNow || timedOut) && Release(stand, v, taxi, ecb))
        {
          VerboseLog.Released(v, stand, (frame - since) / FramesPerMinute);
          excess--;
          remaining--;
          released++;
          continue;
        }
        m_StoppedSinceNext[v] = since;
        // Vanilla never offers FromOutside taxis to stands, so releasing one would not help an empty stand.
        if (timedOut && (taxi.m_State & TaxiFlags.FromOutside) == 0)
          m_TimedOut.Add(v);
      }
      if (s.RebalanceIdleTaxis && waiting.m_Count == 0)
      {
        m_StandTaxis[stand] = remaining;
        foreach (Entity v in m_TimedOut)
          m_Donors.Add(new Donor { Taxi = v, Stand = stand, Depot = em.GetComponentData<Owner>(v).m_Owner, IdleFrames = frame - m_StoppedSinceNext[v], Position = GetPosition(v) });
      }
      return released;
    }

    // Fix A3: each stand that the game failed to serve gets the nearest timed-out idle taxi whose depot may serve its
    // districts and that is within reach. Reach grows with how long the taxi has idled, so fresh idlers only cover
    // nearby demand. Stands with waiting passengers go first, most waiting first, and may take a stand's last taxi;
    // an empty stand without passengers only takes from stands that keep one. The donor stand stops requesting for a
    // while so the taxi is not pulled straight back. The game still picks the released taxi's actual job.
    // shortcut: distance is straight-line, not path cost; switch to a pathfind if taxis get sent across rivers.
    private void Rebalance(EntityCommandBuffer ecb, uint frame, uint timeout)
    {
      EntityManager em = EntityManager;
      m_Starved.Sort((a, b) => b.Waiting.CompareTo(a.Waiting));
      foreach (Starved starved in m_Starved)
      {
        int best = -1;
        float bestDistance = float.MaxValue;
        for (int j = 0; j < m_Donors.Count; j++)
        {
          Donor d = m_Donors[j];
          if (d.Taxi == Entity.Null || d.Stand == starved.Stand || !CanServe(d.Depot, starved.District1, starved.District2))
            continue;
          float reach = TaxiRules.Reach(d.IdleFrames, timeout, FramesPerMinute, kBaseReach, kReachPerIdleMinute);
          float distance = math.distancesq(d.Position, starved.Position);
          if (distance < bestDistance && TaxiRules.CanDonate(starved.Waiting, m_StandTaxis[d.Stand], distance, reach))
          {
            bestDistance = distance;
            best = j;
          }
        }
        if (best < 0)
          continue;
        Donor donor = m_Donors[best];
        m_Donors[best] = default;
        if (!Release(donor.Stand, donor.Taxi, em.GetComponentData<Game.Vehicles.Taxi>(donor.Taxi), ecb))
          continue;
        m_StandTaxis[donor.Stand]--;
        m_StoppedSinceNext.Remove(donor.Taxi);
        m_HoldRequestsUntil[donor.Stand] = frame + (uint)(kHoldRequestMinutes * FramesPerMinute);
        // Retry the starved stand on its next dispatch tick, while the released taxi is a candidate.
        ServiceRequest sr = em.GetComponentData<ServiceRequest>(starved.Request);
        sr.m_Flags |= ServiceRequestFlags.SkipCooldown;
        em.SetComponentData(starved.Request, sr);
        VerboseLog.Rebalanced(donor.Taxi, donor.Stand, starved.Stand, starved.Waiting, math.sqrt(bestDistance));
      }
    }

    // Same rule as AreaUtils.CheckServiceDistrict.
    private bool CanServe(Entity depot, Entity district1, Entity district2)
    {
      if (!EntityManager.HasBuffer<ServiceDistrict>(depot))
        return true;
      DynamicBuffer<ServiceDistrict> districts = EntityManager.GetBuffer<ServiceDistrict>(depot, true);
      if (districts.Length == 0)
        return true;
      if (district1 == Entity.Null && district2 == Entity.Null)
        return false;
      for (int i = 0; i < districts.Length; i++)
      {
        if (districts[i].m_District == district1 || districts[i].m_District == district2)
          return true;
      }
      return false;
    }

    private float3 GetPosition(Entity entity)
    {
      return EntityManager.HasComponent<Game.Objects.Transform>(entity) ? EntityManager.GetComponentData<Game.Objects.Transform>(entity).m_Position : default;
    }

    // Copy of TaxiAISystem.ReturnToDepot (TaxiAISystem.cs:977, re-diff this first after a game update), plus freeing
    // the stand's boarding slot (mirrors UpdateRouteVehiclesJob.RemoveVehicle). Vanilla's tick then restarts the
    // stopped car and re-paths it. Returns false, changing nothing, for a taxi missing what vanilla taxis carry.
    private bool Release(Entity stand, Entity vehicle, Game.Vehicles.Taxi taxi, EntityCommandBuffer ecb)
    {
      EntityManager em = EntityManager;
      if (!em.HasComponent<PathOwner>(vehicle) || !em.HasComponent<Target>(vehicle) || !em.HasComponent<CarCurrentLane>(vehicle) || !em.HasComponent<Owner>(vehicle))
        return false;
      if (em.HasComponent<BoardingVehicle>(stand))
      {
        BoardingVehicle boarding = em.GetComponentData<BoardingVehicle>(stand);
        if (boarding.m_Vehicle == vehicle)
        {
          boarding.m_Vehicle = Entity.Null;
          em.SetComponentData(stand, boarding);
        }
      }
      taxi.m_State &= ~(TaxiFlags.Boarding | TaxiFlags.Requested | TaxiFlags.Disembarking | TaxiFlags.Dispatched);
      taxi.m_State |= TaxiFlags.Returning;
      em.SetComponentData(vehicle, taxi);
      if (em.HasBuffer<ServiceDispatch>(vehicle))
        em.GetBuffer<ServiceDispatch>(vehicle).Clear();
      PathOwner pathOwner = em.GetComponentData<PathOwner>(vehicle);
      Target target = em.GetComponentData<Target>(vehicle);
      VehicleUtils.SetTarget(ref pathOwner, ref target, em.GetComponentData<Owner>(vehicle).m_Owner);
      em.SetComponentData(vehicle, pathOwner);
      em.SetComponentData(vehicle, target);
      // Vanilla clears this in the same tick as ReturnToDepot (RequireNewPath on a stopped car); without it the next tick
      // sees a Returning taxi at its path end and deletes it.
      CarCurrentLane currentLane = em.GetComponentData<CarCurrentLane>(vehicle);
      currentLane.m_LaneFlags &= ~Game.Vehicles.CarLaneFlags.EndOfPath;
      em.SetComponentData(vehicle, currentLane);
      ecb.RemoveComponent<CurrentRoute>(vehicle);
      return true;
    }

    // Fix A1: a starved stand's request backs off up to 255 dispatch passes (~6 in-game hours at the vanilla day
    // length); clamp its cooldown. One cooldown step is one dispatch pass over the request: 16 groups x 16 frames.
    private void CapRetryDelay(int maxCooldown)
    {
      using (NativeArray<Entity> entities = m_RequestQuery.ToEntityArray(Allocator.Temp))
      using (NativeArray<ServiceRequest> serviceRequests = m_RequestQuery.ToComponentDataArray<ServiceRequest>(Allocator.Temp))
      using (NativeArray<TaxiRequest> taxiRequests = m_RequestQuery.ToComponentDataArray<TaxiRequest>(Allocator.Temp))
      {
        for (int i = 0; i < entities.Length; i++)
        {
          ServiceRequest sr = serviceRequests[i];
          if (sr.m_Cooldown <= maxCooldown || (sr.m_Flags & ServiceRequestFlags.Reversed) != 0 || taxiRequests[i].m_Type != TaxiRequestType.Stand)
            continue;
          sr.m_Cooldown = (byte)maxCooldown;
          EntityManager.SetComponentData(entities[i], sr);
        }
      }
    }

    // Confirmed in-game: a bay lane sits inside the stop lane's MasterLane slave range on its owner edge. It is a pocket
    // lane that does not connect at one end at least:
    // vanilla bays read 0/0, a Road Builder bay read start 1, end 0, while the drive lanes beside it read 1/1 and 1/2.
    // shortcut: a drive lane with no connection at one end (a dead end without a U-turn) would also read as a bay; upgrade if that shows up.
    private bool HasBay(Entity lane)
    {
      EntityManager em = EntityManager;
      if (!em.HasComponent<MasterLane>(lane) || !em.HasComponent<Owner>(lane))
        return false;
      MasterLane master = em.GetComponentData<MasterLane>(lane);
      Entity edge = em.GetComponentData<Owner>(lane).m_Owner;
      if (!em.HasBuffer<Game.Net.SubLane>(edge))
        return false;
      DynamicBuffer<Game.Net.SubLane> subLanes = em.GetBuffer<Game.Net.SubLane>(edge, true);
      for (int i = master.m_MinIndex; i <= master.m_MaxIndex && i < subLanes.Length; i++)
      {
        Entity sub = subLanes[i].m_SubLane;
        if (!em.HasComponent<Game.Net.CarLane>(sub) || !em.HasComponent<EdgeLane>(sub))
          continue;
        EdgeLane edgeLane = em.GetComponentData<EdgeLane>(sub);
        if (edgeLane.m_ConnectedStartCount == 0 || edgeLane.m_ConnectedEndCount == 0)
          return true;
      }
      return false;
    }
  }
}
