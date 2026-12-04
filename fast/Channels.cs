using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace fast {
  /// <summary>
  /// 广播频道
  /// </summary>
  static class Channels {
    // send
    public const string ToContext = "context";
    public const string ToRunJsCmd = "runJsCmd";
    public const string ToRunPyCmd = "runPyCmd";
    public const string ToIsJsServerStart = "isJsServerStart";
    public const string ToRefreshJsServer = "refreshJsServer";

    public const string ToIsPyServerStart = "isPyServerStart";
    public const string ToRefreshPyServer = "refreshPyServer";

    public const string ToCliipboardContent = "clipboardContent";
    public const string ToCliipboardRun = "clipboardRun";


    public const string ToFocusCmdContent = "focusCmdContent";
    public const string ToWindowLocationChanged = "windowLocationChanged";
    public const string ToFocusCmdCancel = "focusCmdCancel";
    public const string ToFocusCmdRun = "focusCmdRun";
    public const string ToStopJsServer = "stopJsServer";

    public const string ToStopPyServer = "stopPyServer";
    public const string ToOnInput = "onInput";
    public const string GetPinyin = "getPinyin";
    public const string CtrlAltI = "ctrlAltI"; 
    public const string CtrlAltK = "ctrlAltK"; 
    public const string CtrlAltJ = "ctrlAltJ"; 
    public const string CtrlAltL = "ctrlAltL"; 
    public const string RequestCommon = "requestCommon"; 
    public const string Ctrl3 = "ctrl3"; 
    public const string Ctrl4 = "ctrl4"; 
    public const string Ctrl5 = "ctrl5"; 
    public const string Ctrl6 = "ctrl6"; 
    
    
    // listen
    public const string ListenCmdResult = "result";
    public const string ListenCopyText = "copyText";
    public const string ListenIsJsServerStartResult = "isJsServerStartResult";
    public const string ListenIsPyServerStartResult = "isPyServerStartResult";
    public const string ListenClipboardReturnCmd = "clipboardReturntCmd";
    public const string ListenFocusReturnCmd = "focusReturnCmd";
    public const string ListenSearchBrowserCmd = "searchBrowserCmd";
    public const string ListenReturnOnInput = "onInputReturn";
    public const string SetPinyin = "setPinyin";
    public const string ListenRunCmd = "runCmd";
    public const string HotkeyFromJs = "hotkeyFromJs";





    // lisren + send
    public const string DefaultOpen = "defaultOpenFile";


    // key
    public const string Temp = "temp";
    public const string KeyFastNote = "●keyFastNote";
    public const string KeyFastClip = "●keyFastClip";
    public const string KeyFastLink = "●keyFastLink";
    public const string updateTimeNote = "updateTimeNote";
    public const string updateTimeClip = "updateTimeClip";
    public const string updateTimeLink = "updateTimeLink";
    public const string updateNoteTask= "updateNoteTask";
    public const string updateClipTask= "updateClipTask";
    public const string updateLinkTask = "updateLinkTask";
    public const string KeyBigDirs = "keyBigDirs";
    public const string LastOpenWindows = "lastOpenWindows";
    public const string Desktop = "desktop";
    public const string tempDir = "tempDir";
    public const string copiesForCopyCmd = "__copiesForCopyCmd";
    public const string linesCopiesSuffix = "__linesCopiesSuffix";

    // hashid + key
    public const string KeyFastVars = "fastVars";
    public const string TimeLastRest = "timeLastRest";
    public const string HighStrengthTime = "highStrengthTime";
    public const string ideaFastHwnd = "ideaFastHwnd";
    public const string vsCodeFastHwnd = "vsCodeFastHwnd";
    public const string HighStrengthTimeShow7 = "highStrengthTimeShow7";
    public const string HighStrengthTimeShow8 = "highStrengthTimeShow8";
    public const string IsShowInCmd = "IsShowInCmd";
  }
}


