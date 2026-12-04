using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using FastLocalBridge;

namespace fast {
  /// <summary>Admits real local editor and browser processes without trusting their wire identities.</summary>
  internal static class LocalBridgeProcess {
    private static readonly int WindowsSession = Process.GetCurrentProcess().SessionId;
    private static readonly HashSet<string> JetBrainsImages = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
      "idea64.exe", "idea.exe", "clion64.exe", "pycharm64.exe", "webstorm64.exe", "rider64.exe",
      "datagrip64.exe", "rubymine64.exe", "goland64.exe", "phpstorm64.exe", "rustrover64.exe"
    };
    private static readonly object SignatureSync = new object();
    private static readonly Dictionary<string, Signature> Signatures = new Dictionary<string, Signature>(StringComparer.OrdinalIgnoreCase);
    private sealed class Signature {
      internal long Length, Written;
      internal string Publisher;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct TrustFile {
      internal uint Size;
      [MarshalAs(UnmanagedType.LPWStr)] internal string Path;
      internal IntPtr File, Subject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrustData {
      internal uint Size;
      internal IntPtr Policy, Client;
      internal uint Ui, Revocation, Choice;
      internal IntPtr Info;
      internal uint Action;
      internal IntPtr State, Url;
      internal uint Flags, Context;
      internal IntPtr Settings;
    }

    [DllImport("wintrust.dll", ExactSpelling = true, PreserveSig = true)]
    private static extern int WinVerifyTrust(IntPtr window, ref Guid action, ref TrustData data);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(WindowCallback callback, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr window);

    private delegate bool WindowCallback(IntPtr window, IntPtr parameter);

    /// <summary>Returns the verified editor PID, accounting for VS Code's system PowerShell child.</summary>
    internal static int Editor(Process peer, string client) {
      AssertLocal(peer);
      var image = Image(peer);
      if (client == "vscode") {
        var systemShell = NodeProcessIdentity.CanonicalPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
          "System32", "WindowsPowerShell", "v1.0", "powershell.exe"));
        if (!Same(image, systemShell)) throw new UnauthorizedAccessException();
        using (var editor = Parent(peer)) {
          var editorImage = Image(editor);
          if (!IsCode(editorImage) || !Publisher(editorImage, "Microsoft Corporation")) throw new UnauthorizedAccessException();
          var command = NodeProcessIdentity.BridgeCommandLine(editor, "Code.exe", "Code - Insiders.exe");
          var utility = command.Contains("--type=utility") && command.Contains("--utility-sub-type=node.mojom.NodeService");
          var fork = command.IndexOf("resources\\app\\out\\bootstrap-fork", StringComparison.OrdinalIgnoreCase) >= 0 ||
            command.IndexOf("resources/app/out/bootstrap-fork", StringComparison.OrdinalIgnoreCase) >= 0;
          if (!utility && !fork) throw new UnauthorizedAccessException();
          using (var main = Parent(editor)) {
            if (!Same(Image(main), editorImage) || !HasWindow(main.Id)) throw new UnauthorizedAccessException();
          }
          return editor.Id;
        }
      }
      if (client == "idea" && JetBrainsImages.Contains(Path.GetFileName(image)) &&
          Publisher(image, "JetBrains s.r.o.") && HasWindow(peer.Id)) return peer.Id;
      if (client == "visualstudio" && string.Equals(Path.GetFileName(image), "devenv.exe", StringComparison.OrdinalIgnoreCase) &&
          Publisher(image, "Microsoft Corporation") && HasWindow(peer.Id)) return peer.Id;
      throw new UnauthorizedAccessException();
    }

    /// <summary>Checks this installation's helper image before observing its real parent process.</summary>
    internal static Process HelperParent(Process helper) {
      AssertLocal(helper);
      var expected = NodeProcessIdentity.CanonicalPath(Path.Combine(Path.GetDirectoryName(typeof(LocalBridgeProcess).Assembly.Location), "fastHelper.exe"));
      if (!Same(Image(helper), expected)) throw new UnauthorizedAccessException();
      return Parent(helper);
    }

    /// <summary>Accepts Chromium's direct launcher or its system-cmd compatibility launcher, tied to real stdio ownership.</summary>
    internal static Process BrowserParent(Process helper, int nativePeerPid) {
      var parent = HelperParent(helper);
      var keepParent = false;
      try {
        if (parent.Id == nativePeerPid) {
          Browser(parent);
          keepParent = true;
          return parent;
        }
        var shell = NodeProcessIdentity.CanonicalPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "cmd.exe"));
        if (!Same(Image(parent), shell)) throw new UnauthorizedAccessException();
        var browser = Parent(parent);
        try {
          if (browser.Id != nativePeerPid) throw new UnauthorizedAccessException();
          Browser(browser);
          return browser;
        } catch { browser.Dispose(); throw; }
      } finally { if (!keepParent) parent.Dispose(); }
    }

    /// <summary>Admits only installed, authentically signed Chromium browser main processes.</summary>
    internal static void Browser(Process browser) {
      AssertLocal(browser);
      var image = Image(browser);
      var name = Path.GetFileName(image);
      var chrome = string.Equals(name, "chrome.exe", StringComparison.OrdinalIgnoreCase) &&
        (Publisher(image, "Google LLC") || Publisher(image, "Google Inc"));
      var edge = string.Equals(name, "msedge.exe", StringComparison.OrdinalIgnoreCase) && Publisher(image, "Microsoft Corporation");
      if (!chrome && !edge) throw new UnauthorizedAccessException();
      var command = NodeProcessIdentity.BridgeCommandLine(browser, "chrome.exe", "msedge.exe");
      if (Regex.IsMatch(command, @"(?:^|\s)--type(?:=|\s)", RegexOptions.CultureInvariant)) throw new UnauthorizedAccessException();
    }

    /// <summary>Resolves a native image only while its creation-time-checked process remains alive.</summary>
    private static string Image(Process process) {
      AssertLocal(process);
      var image = NodeProcessIdentity.CanonicalPath(NodeProcessIdentity.ExecutablePath(process));
      LocalBridgePipe.AssertNoReparse(image);
      return image;
    }

    /// <summary>Opens the real parent and rejects PID reuse, cross-session and impossible creation ordering.</summary>
    private static Process Parent(Process child) {
      var parent = Process.GetProcessById(NodeProcessIdentity.ParentProcessId(child));
      try {
        AssertLocal(parent);
        if (parent.StartTime.ToUniversalTime() > child.StartTime.ToUniversalTime()) throw new UnauthorizedAccessException();
        return parent;
      } catch { parent.Dispose(); throw; }
    }

    /// <summary>Restricts bootstrap to live processes in this Host's interactive Windows session.</summary>
    private static void AssertLocal(Process process) {
      if (process.HasExited || process.SessionId != WindowsSession) throw new UnauthorizedAccessException();
    }

    /// <summary>Requires a real visible top-level IDE window without reading its title or document contents.</summary>
    private static bool HasWindow(int pid) {
      var found = false;
      EnumWindows((window, state) => {
        GetWindowThreadProcessId(window, out var owner);
        if (owner != (uint)pid || !IsWindowVisible(window)) return true;
        found = true;
        return false;
      }, IntPtr.Zero);
      return found;
    }

    /// <summary>Recognizes supported Microsoft VS Code executable names after publisher validation.</summary>
    private static bool IsCode(string image) {
      var name = Path.GetFileName(image);
      return name.Equals("Code.exe", StringComparison.OrdinalIgnoreCase) || name.Equals("Code - Insiders.exe", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Compares normalized local installation paths without accepting caller-provided process names.</summary>
    private static bool Same(string left, string right) {
      return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Checks Authenticode once per unchanged file and bounds the in-memory publisher cache.</summary>
    private static bool Publisher(string path, string publisher) {
      var file = new FileInfo(path);
      var length = file.Length;
      var written = file.LastWriteTimeUtc.Ticks;
      lock (SignatureSync) {
        if (Signatures.TryGetValue(path, out var cached) && cached.Length == length && cached.Written == written)
          return cached.Publisher == publisher;
      }
      var signer = TrustedPublisher(path);
      file.Refresh();
      if (file.Length != length || file.LastWriteTimeUtc.Ticks != written) throw new UnauthorizedAccessException();
      lock (SignatureSync) {
        if (Signatures.Count >= 64) Signatures.Clear();
        Signatures[path] = new Signature { Length = length, Written = written, Publisher = signer };
      }
      return signer == publisher;
    }

    /// <summary>Verifies PE code signing without UI or network retrieval before reading its signer identity.</summary>
    private static string TrustedPublisher(string path) {
      var file = new TrustFile { Size = (uint)Marshal.SizeOf(typeof(TrustFile)), Path = path };
      var pointer = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(TrustFile)));
      var action = new Guid("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");
      var data = new TrustData {
        Size = (uint)Marshal.SizeOf(typeof(TrustData)), Ui = 2, Choice = 1, Info = pointer,
        Action = 1, Flags = 0x1000 | 0x10
      };
      try {
        Marshal.StructureToPtr(file, pointer, false);
        if (WinVerifyTrust(new IntPtr(-1), ref action, ref data) != 0) throw new UnauthorizedAccessException();
        using (var certificate = new X509Certificate2(X509Certificate.CreateFromSignedFile(path)))
          return certificate.GetNameInfo(X509NameType.SimpleName, false);
      } finally {
        data.Action = 2;
        WinVerifyTrust(new IntPtr(-1), ref action, ref data);
        Marshal.DestroyStructure(pointer, typeof(TrustFile));
        Marshal.FreeHGlobal(pointer);
      }
    }
  }
}
