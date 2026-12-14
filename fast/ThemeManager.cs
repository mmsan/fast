using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using fast.utils;

namespace fast {
  /// <summary>Loads and switches the application color palette.</summary>
  static class ThemeManager {
    const string ThemePrefix = "themes/Theme.";

    public static string Current { get; private set; } = "dark";
    public static string Preference { get; private set; } = "system";
    private static bool subscribed;
    internal static readonly HashSet<string> EditableColorKeys = new HashSet<string>(StringComparer.Ordinal) {
      "TextPrimaryBrush", "MarkdownStrongBrush", "MarkdownMutedBrush",
      "CodeKeywordBrush", "CodeCommentBrush", "CodeStringBrush",
      "StartupLinkBrush", "StartupLinkHoverBrush", "StartupLinkPressedBrush"
    };
    internal static readonly HashSet<string> LegacyColorKeys = new HashSet<string>(StringComparer.Ordinal) {
      "TextSecondaryBrush", "TextMutedBrush", "TextDisabledBrush", "SettingsNavigationSelectionBrush", "AccentBrush", "MarkdownAccentBrush",
      "MarkdownHeaderSurfaceBrush", "MarkdownLineBrush", "MarkdownBorderBrush", "MarkdownUnderlineBrush",
      "CodeSurfaceBrush", "MarkdownCodeSurfaceBrush", "MarkdownCodeBorderBrush"
    };

    /// <summary>Returns the current theme from the active settings model.</summary>
    public static string ReadConfigured(string path) {
      return Settings.Theme;
    }

    /// <summary>Returns a supported theme preference, falling back to system mode.</summary>
    public static string Normalize(string theme) {
      return string.Equals(theme, "dark", StringComparison.OrdinalIgnoreCase) ? "dark" :
        string.Equals(theme, "light", StringComparison.OrdinalIgnoreCase) ? "light" : "system";
    }

    /// <summary>Applies the selected preference without rebuilding open windows.</summary>
    public static void Apply(string theme) {
      Preference = Normalize(theme);
      if (Application.Current == null) return;
      if (!subscribed) {
        SystemEvents.UserPreferenceChanged += OnSystemPreferenceChanged;
        Application.Current.Exit += (_, __) => SystemEvents.UserPreferenceChanged -= OnSystemPreferenceChanged;
        subscribed = true;
      }
      theme = Preference == "system" ? SystemTheme() : Preference;

      var dictionaries = Application.Current.Resources.MergedDictionaries;
      var source = new Uri($"{ThemePrefix}{(theme == "light" ? "Light" : "Dark")}.xaml", UriKind.Relative);
      var palette = new ResourceDictionary { Source = source };
      palette["MarkdownDimImages"] = theme == "dark";
      foreach (var color in theme == "light" ? Settings.LightColors : Settings.DarkColors) {
        if (!EditableColorKeys.Contains(color.Key) || string.IsNullOrWhiteSpace(color.Value)) continue;
        palette[color.Key] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color.Value));
        if (color.Key == "StartupLinkBrush") palette["StartupCardLinkBrush"] = palette[color.Key];
      }
      if (theme == "dark") palette["StartupCardLinkBrush"] = palette["StartupLinkBrush"];
      var primary = ((SolidColorBrush)palette["TextPrimaryBrush"]).Color;
      palette["TextSecondaryBrush"] = new SolidColorBrush(primary) { Opacity = 0.85 };
      palette["TextMutedBrush"] = new SolidColorBrush(primary) { Opacity = 0.65 };
      palette["TextDisabledBrush"] = new SolidColorBrush(primary) { Opacity = 0.45 };
      for (var i = 0; i < dictionaries.Count; i++) {
        var value = dictionaries[i].Source?.OriginalString;
        if (value == null || value.IndexOf(ThemePrefix, StringComparison.OrdinalIgnoreCase) < 0) continue;
        dictionaries[i] = palette;
        Current = theme;
        ConfigurationRuntimeEffects.ThemeChanged(theme);
        return;
      }

      dictionaries.Insert(0, palette);
      Current = theme;
      ConfigurationRuntimeEffects.ThemeChanged(theme);
    }

    /// <summary>Reads the Windows app color preference used by Explorer-style dialogs.</summary>
    private static string SystemTheme() {
      try {
        var value = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1);
        return Convert.ToInt32(value) == 0 ? "dark" : "light";
      } catch { return "light"; }
    }

    /// <summary>Refreshes the palette when Windows changes its app color preference.</summary>
    private static void OnSystemPreferenceChanged(object sender, UserPreferenceChangedEventArgs e) {
      var app = Application.Current;
      if (app == null || Preference != "system" || app.Dispatcher.HasShutdownStarted) return;
      app.Dispatcher.BeginInvoke(new Action(() => { if (Preference == "system") Apply("system"); }));
    }
  }
}
