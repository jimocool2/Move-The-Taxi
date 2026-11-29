using Move_The_Taxi;
using Xunit;

public class TaxiRulesTests
{
  [Fact] public void HeldStandWithWaitingPassengersIsKept() => Assert.False(TaxiRules.ShouldVeto(waiting: 2, maxTaxis: 3, pending: 0, held: true));
  [Fact] public void HeldEmptyStandIsVetoed() => Assert.True(TaxiRules.ShouldVeto(0, 3, 0, held: true));
  [Fact] public void StandAtCapIsVetoed() => Assert.True(TaxiRules.ShouldVeto(4, 1, 1, held: false));
  [Fact] public void NegativeReserveClampsToZero() => Assert.Equal(0, TaxiRules.ClampReserve(-1));
  [Fact] public void ReserveAboveVanillaClampsToThree() => Assert.Equal(3, TaxiRules.ClampReserve(9));
  [Fact] public void FourWaitingReserveZeroCapsAtOne() => Assert.Equal(1, TaxiRules.MaxTaxis(0, 4));
  [Fact] public void FiveWaitingReserveZeroCapsAtTwo() => Assert.Equal(2, TaxiRules.MaxTaxis(0, 5));
  [Fact] public void NegativeReserveInMaxTaxisIsClamped() => Assert.Equal(0, TaxiRules.MaxTaxis(-1, 0));
  [Fact] public void WaitingStandOutranksEmptyStand() => Assert.True(TaxiRules.Priority(1, 2, 1) > TaxiRules.Priority(0, 3, 0));
  [Fact] public void MoreWaitingRanksHigher() => Assert.True(TaxiRules.Priority(8, 3, 0) > TaxiRules.Priority(2, 3, 0));
  [Fact] public void EmptyStandPriorityIsMissingTaxis() => Assert.Equal(2, TaxiRules.Priority(0, 3, 1));
  [Fact] public void EmptyStandCannotTakeDonorsLastTaxi() => Assert.False(TaxiRules.CanDonate(0, 1, 1f, 10f));
  [Fact] public void StandWithWaitingPassengersMayTakeLastTaxi() => Assert.True(TaxiRules.CanDonate(1, 1, 1f, 10f));
  [Fact] public void TaxiJustOutsideReachIsRefused() => Assert.False(TaxiRules.CanDonate(1, 2, 100.01f, 10f));
  [Fact] public void ReachIs1500AtTimeoutAnd4500HalfHourLater() { Assert.Equal(1500f, TaxiRules.Reach(100, 100, 10f, 1500f, 100f)); Assert.Equal(4500f, TaxiRules.Reach(400, 100, 10f, 1500f, 100f)); }
}
