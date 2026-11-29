using Colossal;
using Colossal.IO.AssetDatabase;
using Game.Modding;
using Game.Settings;
using Game.UI;
using System.Collections.Generic;

namespace Move_The_Taxi
{
  [FileLocation(nameof(Move_The_Taxi))]
  [SettingsUIGroupOrder(kGeneralGroup, kReserveGroup, kTimeoutGroup, kRetryGroup, kAdvancedGroup)]
  [SettingsUIShowGroupName(kGeneralGroup, kReserveGroup, kTimeoutGroup, kRetryGroup, kAdvancedGroup)]
  public class Setting : ModSetting
  {
    public const string kSection = "Main";

    public const string kGeneralGroup = "General";
    public const string kReserveGroup = "Reserve";
    public const string kTimeoutGroup = "Timeout";
    public const string kRetryGroup = "Retry";
    public const string kAdvancedGroup = "Advanced";

    public Setting(IMod mod) : base(mod)
    {
      SetDefaults();
    }

    // Off = vanilla taxi stands (both systems idle; vanilla is never disabled).
    [SettingsUISection(kSection, kGeneralGroup)]
    public bool ModEnabled { get; set; }

    // Max 3: the mod can only lower vanilla's reserve of 3.
    [SettingsUISlider(min = 0, max = 3, step = 1, unit = Unit.kInteger)]
    [SettingsUISection(kSection, kReserveGroup)]
    public int BayStandReserve { get; set; }

    [SettingsUISlider(min = 0, max = 3, step = 1, unit = Unit.kInteger)]
    [SettingsUISection(kSection, kReserveGroup)]
    public int NoBayStandReserve { get; set; }

    [SettingsUISlider(min = 0, max = 120, step = 1, unit = Unit.kInteger)]
    [SettingsUISection(kSection, kTimeoutGroup)]
    public int IdleTimeoutMinutes { get; set; }

    [SettingsUISection(kSection, kTimeoutGroup)]
    public bool RebalanceIdleTaxis { get; set; }

    [SettingsUISection(kSection, kRetryGroup)]
    public bool CapRetryDelay { get; set; }

    [SettingsUISlider(min = 1, max = 360, step = 1, unit = Unit.kInteger)]
    [SettingsUISection(kSection, kRetryGroup)]
    public int MaxRetryMinutes { get; set; }

    [SettingsUISection(kSection, kAdvancedGroup)]
    public bool VerboseLogging { get; set; }

#if DEBUG
    [SettingsUIButton]
    [SettingsUISection(kSection, kAdvancedGroup)]
    public bool ReleaseIdleTaxisNow { set { TaxiStandBalanceSystem.s_ReleaseNow = true; } }
#endif

    public override void SetDefaults()
    {
      ModEnabled = true;
      BayStandReserve = 3;
      NoBayStandReserve = 0;
      IdleTimeoutMinutes = 10;
      RebalanceIdleTaxis = true;
      CapRetryDelay = true;
      MaxRetryMinutes = 20;
      VerboseLogging = false;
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

        { m_Setting.GetOptionGroupLocaleID(Setting.kGeneralGroup), "General" },
        { m_Setting.GetOptionGroupLocaleID(Setting.kReserveGroup), "Idle taxis per stand" },
        { m_Setting.GetOptionGroupLocaleID(Setting.kTimeoutGroup), "Idle timeout" },
        { m_Setting.GetOptionGroupLocaleID(Setting.kRetryGroup), "Starved stands" },
        { m_Setting.GetOptionGroupLocaleID(Setting.kAdvancedGroup), "Advanced" },

        { m_Setting.GetOptionLabelLocaleID(nameof(Setting.ModEnabled)), "Enable mod" },
        { m_Setting.GetOptionDescLocaleID(nameof(Setting.ModEnabled)), "Turn off to get the unmodified taxi stand behaviour of the base game. Takes effect immediately." },

        { m_Setting.GetOptionLabelLocaleID(nameof(Setting.BayStandReserve)), "Stands with a bay" },
        { m_Setting.GetOptionDescLocaleID(nameof(Setting.BayStandReserve)), "How many taxis a stand with its own stop bay keeps when nobody is waiting. Vanilla is 3, the most this mod allows. One more is added per 4 waiting passengers." },
        { m_Setting.GetOptionLabelLocaleID(nameof(Setting.NoBayStandReserve)), "Stands without a bay" },
        { m_Setting.GetOptionDescLocaleID(nameof(Setting.NoBayStandReserve)), "How many taxis a stand on a normal driving lane keeps when nobody is waiting. Taxis waiting there block traffic, so 0 is recommended. Vanilla is 3." },

        { m_Setting.GetOptionLabelLocaleID(nameof(Setting.IdleTimeoutMinutes)), "Timeout (in-game minutes)" },
        { m_Setting.GetOptionDescLocaleID(nameof(Setting.IdleTimeoutMinutes)), "How long a taxi may stand idle before it leaves: taxis above the stand's reserve leave; at any stand, it may leave for an empty stand (see below). Minutes follow the in-game clock, also when another mod changes the day length." },
        { m_Setting.GetOptionLabelLocaleID(nameof(Setting.RebalanceIdleTaxis)), "Move idle taxis to empty stands" },
        { m_Setting.GetOptionDescLocaleID(nameof(Setting.RebalanceIdleTaxis)), "When the game cannot find a taxi for a stand that has waiting passengers, or for an empty stand, the nearest taxi that has idled past the timeout at another stand leaves for it, if its depot may serve that district. Reach starts at 1.5 km and grows 100 m per further in-game minute of idling. Stands with waiting passengers go first and may take a stand's last idle taxi; empty stands only take from stands that keep one. A stand that gave a taxi away does not ask for a replacement for about 23 in-game minutes." },

        { m_Setting.GetOptionLabelLocaleID(nameof(Setting.CapRetryDelay)), "Cap retry delay" },
        { m_Setting.GetOptionDescLocaleID(nameof(Setting.CapRetryDelay)), "A stand that keeps failing to get a taxi asks less and less often, up to once every ~6 in-game hours (vanilla day length). This caps that delay." },
        { m_Setting.GetOptionLabelLocaleID(nameof(Setting.MaxRetryMinutes)), "Maximum retry delay (in-game minutes)" },
        { m_Setting.GetOptionDescLocaleID(nameof(Setting.MaxRetryMinutes)), "The longest a starved stand waits before asking for a taxi again. Lower means more pathfinding while the fleet is exhausted." },

        { m_Setting.GetOptionLabelLocaleID(nameof(Setting.VerboseLogging)), "Verbose logging" },
        { m_Setting.GetOptionDescLocaleID(nameof(Setting.VerboseLogging)), "Write what the mod does to the log: vetoed stand requests, released and moved taxis." },
#if DEBUG
        { m_Setting.GetOptionLabelLocaleID("ReleaseIdleTaxisNow"), "Release idle taxis now" },
        { m_Setting.GetOptionDescLocaleID("ReleaseIdleTaxisNow"), "Debug build only. On the next stand update, release every idle taxi above the stand's reserve, ignoring the timeout. The count is written to the log." },
#endif
      };
    }

    public void Unload()
    {
    }
  }
}
