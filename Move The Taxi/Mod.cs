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
    private Setting m_Setting;

    public void OnLoad(UpdateSystem updateSystem)
    {
      log.Info(nameof(OnLoad));

      if (GameManager.instance.modManager.TryGetExecutableAsset(this, out var asset))
        log.Info($"Current mod asset at {asset.path}");

      m_Setting = new Setting(this);
      m_Setting.RegisterInOptionsUI();
      GameManager.instance.localizationManager.AddSource("en-US", new LocaleEN(m_Setting));


      AssetDatabase.global.LoadSettings(nameof(Move_The_Taxi), m_Setting, new Setting(this));
      Settings = m_Setting;

      // Anchored with the same interval, so it inherits TaxiStandSystem's frame offset; it disables and replaces that system.
      updateSystem.UpdateAfter<TaxiStandBalanceSystem, TaxiStandSystem>(SystemUpdatePhase.GameSimulation);
    }

    public void OnDispose()
    {
      log.Info(nameof(OnDispose));
      if (m_Setting != null)
      {
        m_Setting.UnregisterInOptionsUI();
        m_Setting = null;
      }
    }
  }
}
