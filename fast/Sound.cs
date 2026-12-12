using System.Collections.Generic;
using System.IO;

namespace fast {
  class Sound {
    private static volatile bool enabled;
    private static string soundDirectory;
    private static readonly Dictionary<string, SoundPlayer> players = new Dictionary<string, SoundPlayer>();

    public static SoundPlayer msgSound => GetPlayer("msg");
    public static SoundPlayer errorSound => GetPlayer("error");
    public static SoundPlayer cancelSound => GetPlayer("cancel");
    public static SoundPlayer successSound => GetPlayer("success");
    public static SoundPlayer stopSound => GetPlayer("stop");
    public static SoundPlayer startSound => GetPlayer("start");
    public static SoundPlayer completeSound => GetPlayer("complete");

    /// <summary>Reads the startup sound preference without creating unused ActiveX players.</summary>
    public static void Init() {
      soundDirectory = Path.GetFullPath("./sound");
      enabled = !Settings.IsQuiet;
    }

    /// <summary>Creates and caches requested players on the UI thread, including requests arriving over gRPC.</summary>
    private static SoundPlayer GetPlayer(string name) {
      if (!enabled) return null;
      if (!App.Current.Dispatcher.CheckAccess())
        return App.Current.Dispatcher.Invoke(() => GetPlayer(name));
      if (players.TryGetValue(name, out var player)) return player;
      var path = Path.Combine(soundDirectory, name + ".mp3");
      if (!File.Exists(path)) return null;
      player = new SoundPlayer(path);
      players.Add(name, player);
      return player;
    }
  }
}
