using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using Shell32;

[assembly: AssemblyVersion("1.0.0.0")]

namespace FastTools {
  internal static class Program {
    /// <summary>Deletes old Recycle Bin entries after confirmation or an explicit automation flag.</summary>
    [STAThread]
    private static int Main(string[] args) {
      var automatic = args.Length == 2 && args[1] == "--yes";
      if (args.Length < 1 || args.Length > 2 || args[0] != "recycle-clean" ||
          (args.Length == 2 && !automatic)) {
        Console.WriteLine("Usage: fast-tools recycle-clean [--yes]");
        return 1;
      }

      StreamWriter log = null;
      try {
        var recycleBin = new Shell().NameSpace(10);
        var oldItems = new List<FolderItem2>();
        foreach (FolderItem2 item in recycleBin.Items()) {
          if (item.ExtendedProperty("System.Recycle.DateDeleted") is DateTime deletedAt &&
              (DateTime.Now - deletedAt).TotalDays > 60) {
            oldItems.Add(item);
            if (!automatic) Console.WriteLine($"{deletedAt:yyyy-MM-dd}  {item.Name}");
          }
        }

        if (oldItems.Count == 0) {
          Console.WriteLine("No Recycle Bin items older than 60 days.");
          return 0;
        }

        if (!automatic) {
          Console.Write($"Delete these {oldItems.Count} items permanently? Type DELETE: ");
          if (Console.ReadLine() != "DELETE") {
            return 1;
          }
        }

        log = OpenLog();
        foreach (var item in oldItems) {
          var name = item.Name?.Replace('\r', ' ').Replace('\n', ' ');
          item.InvokeVerb("delete");
          Log(log, $"DELETE REQUESTED {name}");
        }
        Console.WriteLine($"Requested deletion of {oldItems.Count} Recycle Bin items.");
        return 0;
      } catch (Exception error) {
        Console.Error.WriteLine(error.Message);
        return 1;
      } finally {
        log?.Dispose();
      }
    }

    /// <summary>Opens today's deletion log beside the executable and removes dated logs older than three days.</summary>
    private static StreamWriter OpenLog() {
      var logDirectory = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "fast-tools-logs");
      Directory.CreateDirectory(logDirectory);
      foreach (var file in Directory.GetFiles(logDirectory, "*.log")) {
        var name = Path.GetFileNameWithoutExtension(file);
        if (DateTime.TryParseExact(name, "yyyy-MM-dd", CultureInfo.InvariantCulture,
              DateTimeStyles.None, out var date) && date.Date < DateTime.Today.AddDays(-2)) {
          File.Delete(file);
        }
      }
      var path = Path.Combine(logDirectory, DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".log");
      return new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read)) { AutoFlush = true };
    }

    /// <summary>Writes one timestamped entry to the daily log.</summary>
    private static void Log(StreamWriter writer, string message) {
      writer.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}");
    }
  }
}
