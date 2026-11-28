using Colossal;
using Colossal.IO.AssetDatabase;
using Game.Modding;
using Game.Settings;
using Game.UI;
using System.Collections.Generic;

namespace Move_The_Taxi
{
  [FileLocation(nameof(Move_The_Taxi))]
  [SettingsUIGroupOrder(kReserveGroup, kTimeoutGroup, kRetryGroup, kDebugGroup)]
  [SettingsUIShowGroupName(kReserveGroup, kTimeoutGroup, kRetryGroup, kDebugGroup)]
  public class Setting : ModSetting
  {
    public const string kSection = "Main";

    public const string kReserveGroup = "Reserve";
    public const string kTimeoutGroup = "Timeout";
    public const string kRetryGroup = "Retry";
    public const string kDebugGroup = "Debug";

    public Setting(IMod mod) : base(mod)
    {
    }

    [SettingsUISlider(min = 0, max = 5, step = 1, unit = Unit.kInteger)]
    [SettingsUISection(kSection, kReserveGroup)]
    public int BayStandReserve { get; set; } = 3;

    [SettingsUISlider(min = 0, max = 5, step = 1, unit = Unit.kInteger)]
    [SettingsUISection(kSection, kReserveGroup)]
    public int NoBayStandReserve { get; set; } = 0;

    [SettingsUISlider(min = 0, max = 120, step = 1, unit = Unit.kInteger)]
    [SettingsUISection(kSection, kTimeoutGroup)]
    public int IdleTimeoutMinutes { get; set; } = 10;

    [SettingsUISection(kSection, kTimeoutGroup)]
    public bool RebalanceIdleTaxis { get; set; } = true;

    [SettingsUISection(kSection, kRetryGroup)]
    public bool CapRetryDelay { get; set; } = true;

    [SettingsUISlider(min = 1, max = 360, step = 1, unit = Unit.kInteger)]
    [SettingsUISection(kSection, kRetryGroup)]
    public int MaxRetryMinutes { get; set; } = 20;

    [SettingsUIButton]
    [SettingsUISection(kSection, kDebugGroup)]
    public bool ReleaseIdleTaxisNow { set { TaxiStandBalanceSystem.s_ReleaseNow = true; } }

    // Defaults are the property initialisers, which run for both the live and the defaults instance.
    public override void SetDefaults()
    {
    }
  }

  public class LocaleEN : IDictionarySource
  {
    private readonly Setting m_Setting;
    public LocaleEN(Setting setting)
    {
      m_Setting = setting;
    }
    public IEnumerable<KeyValuePair<string, string>> ReadEntries(IList<IDictionaryEntryError> errors, Dictionary<string, int> indexCounts)
    {
      return new Dictionary<string, string>
      {
        { m_Setting.GetSettingsLocaleID(), "Move The Taxi" },
        { m_Setting.GetOptionTabLocaleID(Setting.kSection), "Main" },

        { m_Setting.GetOptionGroupLocaleID(Setting.kReserveGroup), "Idle taxis per stand" },
        { m_Setting.GetOptionGroupLocaleID(Setting.kTimeoutGroup), "Idle timeout" },
        { m_Setting.GetOptionGroupLocaleID(Setting.kRetryGroup), "Starved stands" },
        { m_Setting.GetOptionGroupLocaleID(Setting.kDebugGroup), "Debug" },

        { m_Setting.GetOptionLabelLocaleID(nameof(Setting.BayStandReserve)), "Stands with a bay" },
        { m_Setting.GetOptionDescLocaleID(nameof(Setting.BayStandReserve)), "How many taxis a stand with its own stop bay keeps when nobody is waiting. Vanilla is 3. One more is added per 4 waiting passengers." },
        { m_Setting.GetOptionLabelLocaleID(nameof(Setting.NoBayStandReserve)), "Stands without a bay" },
        { m_Setting.GetOptionDescLocaleID(nameof(Setting.NoBayStandReserve)), "How many taxis a stand on a normal driving lane keeps when nobody is waiting. Taxis waiting there block traffic, so 0 is recommended." },

        { m_Setting.GetOptionLabelLocaleID(nameof(Setting.IdleTimeoutMinutes)), "Timeout (in-game minutes)" },
        { m_Setting.GetOptionDescLocaleID(nameof(Setting.IdleTimeoutMinutes)), "How long a taxi may stand idle before it leaves: at stands without a bay, taxis above the reserve leave; at any stand, it may leave for an empty stand (see below). Checked about every 1.4 in-game minutes." },
        { m_Setting.GetOptionLabelLocaleID(nameof(Setting.RebalanceIdleTaxis)), "Move idle taxis to empty stands" },
        { m_Setting.GetOptionDescLocaleID(nameof(Setting.RebalanceIdleTaxis)), "When the game cannot find a taxi for a stand that has waiting passengers, or for an empty stand, the nearest taxi that has idled past the timeout at another stand leaves for it, if its depot may serve that district. Reach starts at 1.5 km and grows 100 m per further in-game minute of idling. Stands with waiting passengers go first and may take a stand's last idle taxi; empty stands only take from stands that keep one. A stand that gave a taxi away does not ask for a replacement for about 23 in-game minutes." },

        { m_Setting.GetOptionLabelLocaleID(nameof(Setting.CapRetryDelay)), "Cap retry delay" },
        { m_Setting.GetOptionDescLocaleID(nameof(Setting.CapRetryDelay)), "A stand that keeps failing to get a taxi asks less and less often, up to once every ~6 in-game hours. This caps that delay." },
        { m_Setting.GetOptionLabelLocaleID(nameof(Setting.MaxRetryMinutes)), "Maximum retry delay (in-game minutes)" },
        { m_Setting.GetOptionDescLocaleID(nameof(Setting.MaxRetryMinutes)), "The longest a starved stand waits before asking for a taxi again. Lower means more pathfinding while the fleet is exhausted." },

        { m_Setting.GetOptionLabelLocaleID(nameof(Setting.ReleaseIdleTaxisNow)), "Release idle taxis now" },
        { m_Setting.GetOptionDescLocaleID(nameof(Setting.ReleaseIdleTaxisNow)), "On the next stand update, release every idle taxi above the reserve at stands without a bay, ignoring the timeout. The count is written to the log." },
      };
    }

    public void Unload()
    {
    }
  }
}
