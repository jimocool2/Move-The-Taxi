namespace Move_The_Taxi
{
  // The decisions about where taxis go, as plain integer/float math with no game types so a test project can link this file.
  public static class TaxiRules
  {
    // Vanilla's reserve is 3; the veto can only lower it.
    public static int ClampReserve(int reserve) => reserve < 0 ? 0 : reserve > 3 ? 3 : reserve;

    // How many taxis a stand may hold: its reserve plus one per started group of 4 waiting passengers.
    public static int MaxTaxis(int reserve, int waiting) => ClampReserve(reserve) + ((waiting + 3) >> 2);

    // Stands with waiting passengers outrank empty ones (vanilla would rank an empty stand's 3 above 4 waiting with 2 taxis).
    public static int Priority(int waiting, int maxTaxis, int pending) => waiting > 0 ? 100 + waiting : maxTaxis - pending;

    // A held stand (it just gave a taxi away) is only refused while nobody waits there.
    public static bool ShouldVeto(int waiting, int maxTaxis, int pending, bool held) => pending >= maxTaxis || (waiting == 0 && held);

    // A donor taxi may go to a starved stand if it is within reach, and an empty stand never takes a stand's last taxi.
    public static bool CanDonate(int starvedWaiting, int donorStandTaxis, float distSq, float reach)
      => (starvedWaiting > 0 || donorStandTaxis >= 2) && distSq <= reach * reach;

    // Rebalance reach in metres: kBaseReach at the timeout, plus kReachPerIdleMinute per further minute idle.
    public static float Reach(uint idleFrames, uint timeoutFrames, float framesPerMinute, float baseReach, float perMinute)
      => baseReach + perMinute * (idleFrames - timeoutFrames) / framesPerMinute;
  }
}
