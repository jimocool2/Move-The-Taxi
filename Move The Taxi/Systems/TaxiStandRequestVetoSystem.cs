using Colossal.Serialization.Entities;
using Game;
using Game.Common;
using Game.Routes;
using Game.Simulation;
using Unity.Collections;
using Unity.Entities;

namespace Move_The_Taxi
{
  // Fix A2 without replacing vanilla: vanilla TaxiStandSystem asks for up to 3 + ceil(waiting/4) taxis per stand; this
  // runs right before every TaxiDispatchSystem pass and destroys a stand request once the stand has
  // reserve + ceil(waiting/4) taxis on it or on the way, or is in its post-donation hold. Destroying is what dispatch
  // itself does to a request that fails validation, and vanilla re-creates one on its next stand tick if still needed.
  // It also re-ranks the surviving requests so stands with waiting passengers come first.
  // It can only lower the reserve below vanilla's 3. See research/robustness-audit-and-additive-design.md section 5.1.
  public partial class TaxiStandRequestVetoSystem : GameSystemBase
  {
    private SimulationSystem m_SimulationSystem;
    private TaxiStandBalanceSystem m_BalanceSystem;
    private EntityQuery m_RequestQuery;
    private EntityQuery m_StandQuery;
    private bool m_Failed;

    // Same interval as TaxiDispatchSystem; anchored before it, so it inherits its frame offset.
    public override int GetUpdateInterval(SystemUpdatePhase phase) => 16;

    protected override void OnCreate()
    {
      base.OnCreate();
      m_SimulationSystem = World.GetOrCreateSystemManaged<SimulationSystem>();
      m_BalanceSystem = World.GetOrCreateSystemManaged<TaxiStandBalanceSystem>();
      m_RequestQuery = GetEntityQuery(ComponentType.ReadOnly<ServiceRequest>(), ComponentType.ReadOnly<TaxiRequest>(), ComponentType.Exclude<Dispatched>(), ComponentType.Exclude<Deleted>());
      m_StandQuery = GetEntityQuery(ComponentType.ReadWrite<TaxiStand>(), ComponentType.ReadOnly<WaitingPassengers>(), ComponentType.ReadOnly<RouteVehicle>(),
        ComponentType.Exclude<Game.Tools.Temp>(), ComponentType.Exclude<Deleted>());
    }

    protected override void OnGameLoadingComplete(Purpose purpose, GameMode mode)
    {
      base.OnGameLoadingComplete(purpose, mode);
      m_Failed = false;
      Enabled = true;
    }

    protected override void OnUpdate()
    {
      if (m_Failed)
        return;
      try
      {
        Veto();
      }
      catch (System.Exception e)
      {
        // Fail open: vanilla stand requests then go through unchanged.
        m_Failed = true;
        Enabled = false;
        m_BalanceSystem.Enabled = false;
        Mod.log.Error(e, "Move The Taxi disabled itself after an error; the game runs vanilla taxi stands until restart.");
      }
    }

    private void Veto()
    {
      EntityManager em = EntityManager;
      Setting s = Mod.Settings;
      if (!s.ModEnabled)
        return;
      uint frame = m_SimulationSystem.frameIndex;

      // Vanilla clears RequireVehicles only at 3 + ceil(waiting/4) taxis. Clearing it at our max makes dispatch drop
      // requests already on the way and any match a free taxi made in the meantime (ValidateTarget).
      int cleared = 0;
      using (NativeArray<Entity> stands = m_StandQuery.ToEntityArray(Allocator.Temp))
      {
        foreach (Entity stand in stands)
        {
          TaxiStand taxiStand = em.GetComponentData<TaxiStand>(stand);
          if ((taxiStand.m_Flags & TaxiStandFlags.RequireVehicles) == 0)
            continue;
          int max = m_BalanceSystem.MaxTaxis(stand, em.GetComponentData<WaitingPassengers>(stand).m_Count, s);
          if (m_BalanceSystem.CountVehicles(stand, em.GetBuffer<RouteVehicle>(stand, true)) < max)
            continue;
          taxiStand.m_Flags &= ~TaxiStandFlags.RequireVehicles;
          em.SetComponentData(stand, taxiStand);
          cleared++;
        }
      }

      using (NativeArray<Entity> entities = m_RequestQuery.ToEntityArray(Allocator.Temp))
      using (NativeArray<ServiceRequest> serviceRequests = m_RequestQuery.ToComponentDataArray<ServiceRequest>(Allocator.Temp))
      using (NativeArray<TaxiRequest> taxiRequests = m_RequestQuery.ToComponentDataArray<TaxiRequest>(Allocator.Temp))
      using (NativeList<Entity> veto = new NativeList<Entity>(Allocator.Temp))
      {
        for (int i = 0; i < entities.Length; i++)
        {
          TaxiRequest request = taxiRequests[i];
          if (request.m_Type != TaxiRequestType.Stand || (serviceRequests[i].m_Flags & ServiceRequestFlags.Reversed) != 0)
            continue;
          Entity stand = request.m_Seeker;
          if (!em.HasComponent<TaxiStand>(stand) || !em.HasComponent<WaitingPassengers>(stand) || !em.HasBuffer<RouteVehicle>(stand) || !em.HasBuffer<DispatchedRequest>(stand))
            continue;
          int waiting = em.GetComponentData<WaitingPassengers>(stand).m_Count;
          int maxTaxiCount = m_BalanceSystem.MaxTaxis(stand, waiting, s);
          int pending = m_BalanceSystem.CountVehicles(stand, em.GetBuffer<RouteVehicle>(stand, true));
          DynamicBuffer<DispatchedRequest> dispatched = em.GetBuffer<DispatchedRequest>(stand, true);
          for (int j = 0; j < dispatched.Length; j++)
          {
            if (dispatched[j].m_VehicleRequest != entities[i])
              pending++;
          }
          if (TaxiRules.ShouldVeto(waiting, maxTaxiCount, pending, m_BalanceSystem.IsHeld(stand, frame)))
          {
            veto.Add(entities[i]);
            continue;
          }
          // Vanilla's priority is maxTaxiCount - pending, so an empty stand (3) outranks one with 4 waiting and 2 taxis (2).
          // A taxi with several dispatches picks the highest (TaxiAISystem:856): waiting passengers go first, most first.
          int priority = TaxiRules.Priority(waiting, maxTaxiCount, pending);
          if (request.m_Priority != priority)
          {
            request.m_Priority = priority;
            em.SetComponentData(entities[i], request);
          }
        }
        if (veto.Length != 0)
          em.DestroyEntity(veto.AsArray());
        VerboseLog.Veto(veto.Length, cleared, frame);
      }
    }
  }
}
