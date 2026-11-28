using System.Collections.Generic;
using Colossal.Serialization.Entities;
using Game;
using Game.Areas;
using Game.City;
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
using UnityEngine;

namespace Move_The_Taxi
{
  // Replaces vanilla TaxiStandSystem (disabled in OnCreate) with the same per-stand tick, except the idle reserve
  // ("3" in RouteUtils.GetMaxTaxiCount) comes from settings and depends on whether the stand has its own bay.
  // Also caps the starved-stand retry delay, releases taxis idling at stands without a bay, and moves long-idle taxis
  // to empty stands.
  // See research/taxi-stands-and-queues.md. Main thread on purpose: about one stand and one request each per 256 frames.
  public partial class TaxiStandBalanceSystem : GameSystemBase
  {
    private const float kFramesPerMinute = 262144f / 1440f;
    private const int kTickFrames = 256;

    public static bool s_ReleaseNow;

    private SimulationSystem m_SimulationSystem;
    private CitySystem m_CitySystem;
    private PrefabSystem m_PrefabSystem;
    private EndFrameBarrier m_EndFrameBarrier;
    private EntityQuery m_StandQuery;
    private EntityQuery m_RequestQuery;
    private EntityArchetype m_RequestArchetype;

    private readonly Dictionary<Entity, bool> m_IsBayPrefab = new Dictionary<Entity, bool>();
    private Dictionary<Entity, uint> m_StoppedSince = new Dictionary<Entity, uint>();
    private Dictionary<Entity, uint> m_StoppedSinceNext = new Dictionary<Entity, uint>();
    private readonly Dictionary<Entity, uint> m_HoldRequestsUntil = new Dictionary<Entity, uint>();
    private readonly List<Entity> m_TimedOut = new List<Entity>();
    private readonly List<Donor> m_Donors = new List<Donor>();
    private readonly List<Starved> m_Starved = new List<Starved>();
    private readonly Dictionary<Entity, int> m_StandTaxis = new Dictionary<Entity, int>();

    // How long a stand that gave a taxi away does not ask for a new one (16 ticks, about 23 in-game minutes).
    private const uint kHoldRequestFrames = 16 * kTickFrames;

    // Rebalance reach in metres: this far once a taxi times out, plus this much per further in-game minute idle
    // (so 1.5 km at the timeout, 4.5 km after another half hour).
    private const float kBaseReach = 1500f;
    private const float kReachPerIdleMinute = 100f;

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
      m_CitySystem = World.GetOrCreateSystemManaged<CitySystem>();
      m_PrefabSystem = World.GetOrCreateSystemManaged<PrefabSystem>();
      m_EndFrameBarrier = World.GetOrCreateSystemManaged<EndFrameBarrier>();
      m_StandQuery = GetEntityQuery(ComponentType.ReadWrite<TaxiStand>(), ComponentType.ReadOnly<Game.Routes.TransportStop>(), ComponentType.Exclude<Temp>(), ComponentType.Exclude<Deleted>());
      m_RequestQuery = GetEntityQuery(ComponentType.ReadWrite<ServiceRequest>(), ComponentType.ReadOnly<TaxiRequest>(), ComponentType.Exclude<Dispatched>(), ComponentType.Exclude<Deleted>());
      m_RequestArchetype = EntityManager.CreateArchetype(ComponentType.ReadWrite<ServiceRequest>(), ComponentType.ReadWrite<TaxiRequest>(), ComponentType.ReadWrite<RequestGroup>());
      RequireForUpdate(m_StandQuery);
      // Last, so a throw above leaves vanilla running.
      World.GetOrCreateSystemManaged<TaxiStandSystem>().Enabled = false;
    }

    protected override void OnGameLoadingComplete(Purpose purpose, GameMode mode)
    {
      base.OnGameLoadingComplete(purpose, mode);
      m_StoppedSince.Clear();
      m_HoldRequestsUntil.Clear();
    }

    protected override void OnUpdate()
    {
      Setting s = Mod.Settings;
      uint frame = m_SimulationSystem.frameIndex;
      bool releaseNow = s_ReleaseNow;
      s_ReleaseNow = false;

      if (s.CapRetryDelay)
        CapRetryDelay((int)math.clamp(s.MaxRetryMinutes * kFramesPerMinute / kTickFrames, 0, 255));

      EntityCommandBuffer ecb = m_EndFrameBarrier.CreateCommandBuffer();
      ushort fee = GetStartingFee();
      uint timeout = (uint)(s.IdleTimeoutMinutes * kFramesPerMinute);
      int released = 0;
      m_Donors.Clear();
      m_Starved.Clear();
      m_StandTaxis.Clear();

      using (NativeArray<Entity> stands = m_StandQuery.ToEntityArray(Allocator.Temp))
      {
        foreach (Entity stand in stands)
          released += TickStand(stand, s, ecb, fee, frame, timeout, releaseNow);
      }

      int moved = Rebalance(ecb, frame, timeout);
      if (moved != 0)
        Mod.log.Info($"Rebalance: sent {moved} idle taxi(s) towards empty stands.");

      // Keep timers only for taxis still idling, so departed or deleted taxis drop out.
      (m_StoppedSince, m_StoppedSinceNext) = (m_StoppedSinceNext, m_StoppedSince);
      m_StoppedSinceNext.Clear();

      if (releaseNow)
        Mod.log.Info($"Release button: released {released} idle taxi(s).");
    }

    private int TickStand(Entity stand, Setting s, EntityCommandBuffer ecb, ushort fee, uint frame, uint timeout, bool releaseNow)
    {
      EntityManager em = EntityManager;
      TaxiStand taxiStand = em.GetComponentData<TaxiStand>(stand);
      WaitingPassengers waiting = em.GetComponentData<WaitingPassengers>(stand);
      Entity lane = em.HasComponent<RouteLane>(stand) ? em.GetComponentData<RouteLane>(stand).m_EndLane : Entity.Null;
      bool hasBay = HasBay(lane);
      int reserve = hasBay ? s.BayStandReserve : s.NoBayStandReserve;
      int maxTaxiCount = reserve + ((waiting.m_Count + 3) >> 2);

      // Vanilla CheckVehicles: drop taxis that no longer belong to this stand.
      DynamicBuffer<RouteVehicle> vehicles = em.GetBuffer<RouteVehicle>(stand);
      for (int i = 0; i < vehicles.Length;)
      {
        Entity v = vehicles[i].m_Vehicle;
        if (em.HasComponent<CurrentRoute>(v) && em.GetComponentData<CurrentRoute>(v).m_Route == stand)
          i++;
        else
          vehicles.RemoveAt(i);
      }
      int count = vehicles.Length;

      // Vanilla CheckRequests.
      DynamicBuffer<DispatchedRequest> requests = em.GetBuffer<DispatchedRequest>(stand);
      for (int i = 0; i < requests.Length; i++)
      {
        if (!em.HasComponent<TaxiRequest>(requests[i].m_VehicleRequest))
          requests.RemoveAtSwapBack(i--);
      }
      if (em.HasComponent<Dispatched>(taxiStand.m_TaxiRequest))
      {
        requests.Add(new DispatchedRequest { m_VehicleRequest = taxiStand.m_TaxiRequest });
        taxiStand.m_TaxiRequest = Entity.Null;
      }

      if (count < maxTaxiCount)
      {
        taxiStand.m_Flags |= TaxiStandFlags.RequireVehicles;
        int pending = count + requests.Length;
        bool holdRequests = m_HoldRequestsUntil.TryGetValue(stand, out uint holdUntil) && (int)(holdUntil - frame) > 0;
        if (pending < maxTaxiCount && !holdRequests && !em.HasComponent<TaxiRequest>(taxiStand.m_TaxiRequest))
        {
          GetDistricts(lane, out Entity d1, out Entity d2);
          Entity request = ecb.CreateEntity(m_RequestArchetype);
          ecb.SetComponent(request, new TaxiRequest(stand, d1, d2, TaxiRequestType.Stand, maxTaxiCount - pending));
          ecb.SetComponent(request, new RequestGroup(16u));
        }
      }
      else
      {
        taxiStand.m_Flags &= ~TaxiStandFlags.RequireVehicles;
      }

      // A candidate for Rebalance: its open request has failed at least once (the game found no taxi), and either
      // passengers are waiting and it is short of taxis, or it is empty with nothing on the way.
      int pendingTaxis = count + requests.Length;
      if (pendingTaxis < maxTaxiCount && (waiting.m_Count > 0 || pendingTaxis == 0)
          && em.HasComponent<ServiceRequest>(taxiStand.m_TaxiRequest)
          && em.GetComponentData<ServiceRequest>(taxiStand.m_TaxiRequest).m_FailCount > 0)
      {
        TaxiRequest open = em.GetComponentData<TaxiRequest>(taxiStand.m_TaxiRequest);
        m_Starved.Add(new Starved { Stand = stand, Request = taxiStand.m_TaxiRequest, District1 = open.m_District1, District2 = open.m_District2, Waiting = waiting.m_Count, Position = GetPosition(stand) });
      }

      if (taxiStand.m_StartingFee != fee)
      {
        taxiStand.m_StartingFee = fee;
        ecb.AddComponent<PathfindUpdated>(stand);
      }
      em.SetComponentData(stand, taxiStand);

      // Fix B: at stands without a bay, release idle taxis beyond the reserve once stopped longer than the timeout.
      // Fix A3: at any stand, offer the other timed-out idle taxis to empty stands (Rebalance), keeping at least one here.
      int released = 0;
      if (waiting.m_Count != 0)
        return 0;
      int excess = hasBay ? 0 : count - reserve;
      int remaining = count;
      m_TimedOut.Clear();
      // Newest assignment first, so the taxi at the front keeps its boarding slot.
      for (int i = vehicles.Length - 1; i >= 0; i--)
      {
        Entity v = vehicles[i].m_Vehicle;
        if (!em.HasComponent<Stopped>(v) || !em.HasComponent<Game.Vehicles.Taxi>(v))
          continue;
        Game.Vehicles.Taxi taxi = em.GetComponentData<Game.Vehicles.Taxi>(v);
        const TaxiFlags busy = TaxiFlags.Requested | TaxiFlags.Dispatched | TaxiFlags.Transporting | TaxiFlags.Disembarking | TaxiFlags.Returning;
        if ((taxi.m_State & busy) != 0 || (em.HasBuffer<Passenger>(v) && em.GetBuffer<Passenger>(v, true).Length != 0))
          continue;
        if (!m_StoppedSince.TryGetValue(v, out uint since))
          since = frame;
        bool timedOut = frame - since >= timeout;
        if (excess > 0 && (releaseNow || timedOut))
        {
          Release(stand, v, taxi, ecb);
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
      if (s.RebalanceIdleTaxis)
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
    private int Rebalance(EntityCommandBuffer ecb, uint frame, uint timeout)
    {
      EntityManager em = EntityManager;
      int moved = 0;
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
          if (starved.Waiting == 0 && m_StandTaxis[d.Stand] < 2)
            continue;
          float reach = kBaseReach + kReachPerIdleMinute * (d.IdleFrames - timeout) / kFramesPerMinute;
          float distance = math.distancesq(d.Position, starved.Position);
          if (distance < bestDistance && distance <= reach * reach)
          {
            bestDistance = distance;
            best = j;
          }
        }
        if (best < 0)
          continue;
        Donor donor = m_Donors[best];
        m_Donors[best] = default;
        m_StandTaxis[donor.Stand]--;
        Release(donor.Stand, donor.Taxi, em.GetComponentData<Game.Vehicles.Taxi>(donor.Taxi), ecb);
        m_StoppedSinceNext.Remove(donor.Taxi);
        m_HoldRequestsUntil[donor.Stand] = frame + kHoldRequestFrames;
        // Retry the starved stand on its next dispatch tick, while the released taxi is a candidate.
        ServiceRequest sr = em.GetComponentData<ServiceRequest>(starved.Request);
        sr.m_Flags |= ServiceRequestFlags.SkipCooldown;
        em.SetComponentData(starved.Request, sr);
        moved++;
      }
      return moved;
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

    // Copy of TaxiAISystem.ReturnToDepot, plus freeing the stand's boarding slot (mirrors UpdateRouteVehiclesJob.RemoveVehicle).
    // Vanilla's tick then restarts the stopped car and re-paths it.
    private void Release(Entity stand, Entity vehicle, Game.Vehicles.Taxi taxi, EntityCommandBuffer ecb)
    {
      EntityManager em = EntityManager;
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
    }

    // Fix A1: a starved stand's request backs off up to ~6 in-game hours; clamp its cooldown.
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

    // Confirmed in-game: a bay-lane prefab sits inside the stop lane's MasterLane slave range on its owner edge.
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
        if (em.HasComponent<PrefabRef>(sub) && IsBayPrefab(em.GetComponentData<PrefabRef>(sub).m_Prefab))
          return true;
      }
      return false;
    }

    // shortcut: matches lane prefabs by name ("CarBayLane" and anything containing "Bay"); modded bay lanes named otherwise are missed, check the log.
    private bool IsBayPrefab(Entity prefab)
    {
      if (m_IsBayPrefab.TryGetValue(prefab, out bool isBay))
        return isBay;
      isBay = m_PrefabSystem.TryGetPrefab(prefab, out PrefabBase p) && p.name.IndexOf("Bay", System.StringComparison.Ordinal) >= 0;
      m_IsBayPrefab[prefab] = isBay;
      if (isBay)
        Mod.log.Info($"Bay lane prefab detected: {p.name}");
      return isBay;
    }

    // Copy of vanilla TaxiStandTickJob's starting-fee calculation.
    private ushort GetStartingFee()
    {
      Entity city = m_CitySystem.City;
      if (!CityUtils.CheckOption(EntityManager.GetComponentData<Game.City.City>(city), CityOption.PaidTaxiStart))
        return 0;
      float value = 0f;
      CityUtils.ApplyModifier(ref value, EntityManager.GetBuffer<CityModifier>(city, true), CityModifierType.TaxiStartingFee);
      return (ushort)math.clamp(Mathf.RoundToInt(value), 0, 65535);
    }

    // Copy of vanilla TaxiStandTickJob.GetDistricts.
    private void GetDistricts(Entity entity, out Entity district1, out Entity district2)
    {
      EntityManager em = EntityManager;
      while (true)
      {
        if (em.HasComponent<BorderDistrict>(entity))
        {
          BorderDistrict b = em.GetComponentData<BorderDistrict>(entity);
          district1 = b.m_Left;
          district2 = b.m_Right;
          return;
        }
        if (em.HasComponent<CurrentDistrict>(entity))
        {
          district1 = district2 = em.GetComponentData<CurrentDistrict>(entity).m_District;
          return;
        }
        if (!em.HasComponent<Owner>(entity))
          break;
        entity = em.GetComponentData<Owner>(entity).m_Owner;
      }
      district1 = Entity.Null;
      district2 = Entity.Null;
    }
  }
}
