using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using fast.cmds;
using fast.utils;
using ServiceStack.Common;

namespace fast.loader {
  [Loader]
  public class Notes {
    /// <summary>
    /// key：pinyin   value：cmd
    /// </summary>
    public static List<CmdBean> mCmds = new List<CmdBean>();


    private static readonly object StateGate = new object();
    private static volatile bool contentSourceActive;
    private static long refreshVersion;
    private static int receiptWritePending;
    internal static bool AcceptanceReceiptPending => Volatile.Read(ref receiptWritePending) != 0;
    internal static bool ContentSourceActive => contentSourceActive || SettingsService.Snapshot().Project.HexoContentSourceAdopted;
    internal static string TakeoverPersistenceError { get; private set; }
    internal static CmdBean[] LegacyContentSnapshot() { lock (StateGate) return mCmds.ToArray(); }
    internal static void ResumeLegacyAfterRollback() {
      if (AcceptanceReceiptPending || SettingsService.Snapshot().Project.HexoContentSourceAdopted)
        throw new InvalidOperationException("HEXO_ROLLBACK_BUSY");
      lock (StateGate) { contentSourceActive = false; refreshVersion++; TakeoverPersistenceError = null; }
      Refresh();
    }

    /// <summary>Called only after the authenticated replacement source has published successfully.</summary>
    internal static void SetContentSourceActive(bool active) {
      if (!active) return; // Disable, removal and disconnect must never resurrect the legacy source.
      lock (StateGate) {
        contentSourceActive = true;
        refreshVersion++;
        foreach (var command in mCmds) command.isInvalid = true;
        mCmds = new List<CmdBean>();
      }
      // Never call storage/Core or wait for the dispatcher while the runtime holds its session lease.
      if (Interlocked.CompareExchange(ref receiptWritePending, 1, 0) == 0)
        ThreadPool.QueueUserWorkItem(_ => {
          try {
            SettingsService.RecordHexoContentSourceAdopted();
            TakeoverPersistenceError = null;
          } catch {
            TakeoverPersistenceError = "Hexo takeover could not be saved. Legacy loading may return after restart.";
            Log.Error(TakeoverPersistenceError);
          } finally { Interlocked.Exchange(ref receiptWritePending, 0); }
        });
    }

    public static void Init() { Refresh(); }
    public static int Count() { lock (StateGate) return mCmds.Count; }

    #region init
    public static void Refresh() {
      var adopted = ContentSourceActive;
      long version;
      lock (StateGate) {
        version = ++refreshVersion;
        foreach (var command in mCmds) command.isInvalid = true;
        mCmds = new List<CmdBean>();
        if (contentSourceActive || adopted) return;
      }
      var directoryPath = Settings.HexoNote;
      if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath)) return;
      var commands = new List<CmdBean>();
      foreach (var file in new DirectoryInfo(directoryPath).GetFiles("*.md", SearchOption.AllDirectories))
        commands.Add(GetCmd(file));
      lock (StateGate) {
        if (contentSourceActive || version != refreshVersion) return;
        mCmds = commands;
      }
      // A concurrent takeover invalidates these same objects before they can execute.
      Search.Default().Add(commands);
      TaskInit.Init();
    }

    private static CmdBean GetCmd(FileInfo file) {
      var name = Regex.Replace(file.Name, @"\.md$", "");
      var cmd = new CmdBean {
        WhatEnum = CmdWhatEnum.Notes,
        Name = name,
        FilePath = file.FullName,
        IcoString = IconFont.markdown,
        Executor = name,
      };
      cmd.EditEven += Cmd_EditEven;
      return cmd;
    }


    private static void Cmd_EditEven(object sender, EventArgs e) {
      var cmd = (CmdBean)sender;
      var file = cmd.FilePath;


      CodeEdit.Edit(file, (h, ee) => {
       
      });
    }

    #endregion


  }
}
