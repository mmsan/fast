using System;

namespace fast.cmds
{
    /// <summary>
    /// 焦点窗口变化 → js
    /// </summary>
    [Serializable]
    public class FocusCmdContentBean
    {
        public string title { get; set; }
        public string dir { get; set; }
        public string process { get; set; }
        public string className { get; set; }
        public string hwnd { get; set; }
        public bool isNew { get; set; }
        public ClipbaordContent clipboard { get; set; }
        public int x { get; set; }
        public int y { get; set; }
        public int width { get; set; }
        public int height { get; set; }
        public bool isScreenFull { get; set; }
        public bool skipFocusCommands { get; set; }
        public WindowScreenInfo monitor { get; set; }
        public WindowScreenInfo[] screens { get; set; }
        private FocusCmdContentBean previous;
        public FocusCmdContentBean lastFocusContent { get; set; }

        /// <summary>Keep one distinct window for Node reconnects without retaining clipboard history.</summary>
        public void RememberPrevious(FocusCmdContentBean current)
        {
            if (current == null) return;
            if (current.hwnd == hwnd && current.process == process) {
                previous = current.previous;
                return;
            }
            previous = (FocusCmdContentBean)current.MemberwiseClone();
            previous.previous = null;
            previous.lastFocusContent = null;
            previous.clipboard = null;
        }

        /// <summary>Copies the current window for startup state synchronization without running focus commands.</summary>
        public FocusCmdContentBean ForStartupSync()
        {
            var copy = (FocusCmdContentBean)MemberwiseClone();
            copy.skipFocusCommands = true;
            copy.lastFocusContent = previous;
            return copy;
        }
  }

    /// <summary>Physical desktop coordinates and identity of one connected display.</summary>
    public sealed class WindowScreenInfo {
        public string name { get; set; }
        public bool primary { get; set; }
        public double dpi { get; set; }
        public int x { get; set; }
        public int y { get; set; }
        public int width { get; set; }
        public int height { get; set; }
        public int workX { get; set; }
        public int workY { get; set; }
        public int workWidth { get; set; }
        public int workHeight { get; set; }
    }
}
