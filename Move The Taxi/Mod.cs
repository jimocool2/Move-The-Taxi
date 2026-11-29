using Colossal.IO.AssetDatabase;
using Colossal.Logging;
using Game;
using Game.Modding;
using Game.Simulation;
using Game.SceneFlow;

namespace Move_The_Taxi
{
  public class Mod : IMod
  {
    public static ILog log = LogManager.GetLogger($"{nameof(Move_The_Taxi)}.{nameof(Mod)}").SetShowsErrorsInUI(false);
    public static Setting Settings;

    public void OnLoad(UpdateSystem updateSystem)
    {
      log.Info(nameof(OnLoad));

      if (GameManager.instance.modManager.TryGetExecutableAsset(this, out var asset))
        log.Info($"Current mod asset at {asset.path}");

      Settings = new Setting(this);
      Settings.RegisterInOptionsUI();
      GameManager.instance.localizationManager.AddSource("en-US", new LocaleEN(Settings));

      AssetDatabase.global.LoadSettings(nameof(Move_The_Taxi), Settings, new Setting(this));

      // Both anchored with their anchor's interval, so they inherit its frame offset. Vanilla stays enabled.
      updateSystem.UpdateAfter<TaxiStandBalanceSystem, TaxiStandSystem>(SystemUpdatePhase.GameSimulation);
      updateSystem.UpdateBefore<TaxiStandRequestVetoSystem, TaxiDispatchSystem>(SystemUpdatePhase.GameSimulation);
    }

    public void OnDispose()
    {
      log.Info(nameof(OnDispose));
      if (Settings != null)
      {
        Settings.UnregisterInOptionsUI();
      }
    }
  }
}
