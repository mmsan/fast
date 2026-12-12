using System;
using System.Collections.Generic;
using Newtonsoft.Json;

namespace fast {
  /// <summary>The complete persisted application configuration.</summary>
  public sealed class SettingsModel {
    public int SchemaVersion { get; set; } = 1;
    public long Revision { get; set; }
    public string Locale { get; set; } = "";
    public string Theme { get; set; } = "system";
    public Dictionary<string, string> DarkColors { get; set; } = new Dictionary<string, string>();
    public Dictionary<string, string> LightColors { get; set; } = new Dictionary<string, string>();
    public string Font { get; set; } = FontManager.DefaultFonts;
    public string CodeFont { get; set; } = FontManager.DefaultCodeFonts;
    public ProjectSettings Project { get; set; } = new ProjectSettings();
    public SearchSettings Search { get; set; } = new SearchSettings();
    public AutoCloseWindowSettings AutoCloseWindow { get; set; } = new AutoCloseWindowSettings();
    public List<string> AutoCloseWindowLater { get; set; } = new List<string>();
    public List<string> AutoCloseProcess { get; set; } = new List<string>();
    public List<string> AutoCloseProcessLostFocus { get; set; } = new List<string>();
    public List<string> WithoutBackupPointProcess { get; set; } = new List<string>();
    public List<List<string>> Synonym { get; set; } = new List<List<string>>();
    public Dictionary<string, string> DefaultRegexp { get; set; } = new Dictionary<string, string>();
    public bool EnableCtrlSpace { get; set; } = true;
    public bool EnableFJShortcuts { get; set; } = true;
    public bool EnableShiftTapShortcuts { get; set; }
    public bool EnableShiftF13Shortcuts { get; set; } = true;
    public bool IsAutoRun { get; set; } = true;
    public bool AutoHideTaskbar { get; set; }
    public bool EnableRest { get; set; } = true;
    public bool IsQuiet { get; set; }
    public string EditerPath { get; set; } = "";

    /// <summary>Returns a fresh model with application defaults.</summary>
    public static SettingsModel CreateDefaults() { return new SettingsModel(); }

    /// <summary>Returns an independent deep copy for editing.</summary>
    public SettingsModel Clone() { return JsonConvert.DeserializeObject<SettingsModel>(JsonConvert.SerializeObject(this)); }
  }

  /// <summary>Configured project directories and remote note address.</summary>
  public sealed class ProjectSettings {
    public const string DefaultHexoNoteLocalBaseUrl = "http://127.0.0.1:4000/";
    public const string DefaultHexoNoteBaseUrl = "";
    public string Nodejs { get; set; } = "";
    public string Python { get; set; } = "";
    public string Bat { get; set; } = "";
    public string HexoNote { get; set; } = "";
    // Lifecycle receipt only; this never grants script execution or storage authority.
    public bool HexoContentSourceAdopted { get; set; }
    public string HexoNoteLocalBaseUrl { get; set; } = DefaultHexoNoteLocalBaseUrl;
    public string HexoNoteBaseUrl { get; set; } = DefaultHexoNoteBaseUrl;
    public string Note { get; set; } = "";
  }

  /// <summary>Search directories.</summary>
  public sealed class SearchSettings {
    public List<string> Path { get; set; } = new List<string>();
    public List<string> PathRoot { get; set; } = new List<string>();
  }

  /// <summary>Window and process close rules.</summary>
  public sealed class AutoCloseWindowSettings {
    public List<string> Title { get; set; } = new List<string>();
    public List<string> ClassName { get; set; } = new List<string>();
    public List<string> ProcessName { get; set; } = new List<string>();
  }
}
