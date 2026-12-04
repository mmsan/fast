using System;
using System.Text;

namespace fast {
  // No Win32/WPF dependencies: all time and target observations are supplied by the caller.
  internal struct AutoDotTarget : IEquatable<AutoDotTarget> {
    public readonly IntPtr Foreground;
    public readonly IntPtr Focus;
    public readonly uint Thread;
    public readonly long FocusGeneration;
    public AutoDotTarget(IntPtr foreground, IntPtr focus, uint thread, long focusGeneration) {
      Foreground = foreground; Focus = focus; Thread = thread; FocusGeneration = focusGeneration;
    }
    public bool IsValid { get { return Foreground != IntPtr.Zero && Focus != IntPtr.Zero && Thread != 0; } }
    public bool Equals(AutoDotTarget other) {
      return Foreground == other.Foreground && Focus == other.Focus && Thread == other.Thread &&
             FocusGeneration == other.FocusGeneration;
    }
    public override bool Equals(object obj) { return obj is AutoDotTarget && Equals((AutoDotTarget)obj); }
    public override int GetHashCode() { return Foreground.GetHashCode() ^ Focus.GetHashCode() ^ Thread.GetHashCode() ^ FocusGeneration.GetHashCode(); }
  }

  internal sealed class AutoDotState {
    private readonly object gate = new object();
    private readonly StringBuilder text = new StringBuilder();
    private AutoDotTarget target;
    private bool ready;
    private long firstCharacter = -1;
    private long generation;
    private long execution;
    private bool executionValid;
    private long positioningToken;
    private int positioningDepth;
    internal const long InputWindowMilliseconds = 2000;

    public bool IsExecuting { get { lock (gate) return execution != 0; } }

    private void InvalidateCore() {
      ready = false;
      text.Clear();
      firstCharacter = -1;
      executionValid = false;
    }
    public void Invalidate() { lock (gate) InvalidateCore(); }
    public void ObserveTarget(AutoDotTarget current) {
      lock (gate) if (!current.IsValid || !target.Equals(current)) InvalidateCore();
    }
    public void Start(AutoDotTarget current) {
      lock (gate) {
        InvalidateCore();
        if (execution != 0 || !current.IsValid) return;
        target = current;
        ready = true;
      }
    }
    public void Append(AutoDotTarget current, string value, long now) {
      lock (gate) {
        if (!current.IsValid || !target.Equals(current)) InvalidateCore();
        if (execution != 0 || !ready || string.IsNullOrEmpty(value)) return;
        if (firstCharacter < 0) {
          if (string.IsNullOrWhiteSpace(value)) return;
          firstCharacter = now;
        }
        if (now < firstCharacter || now - firstCharacter > InputWindowMilliseconds) {
          InvalidateCore(); return;
        }
        text.Append(value);
      }
    }
    public void Backspace(AutoDotTarget current, long now) {
      lock (gate) {
        if (!current.IsValid || !target.Equals(current) || execution != 0 || !ready ||
            firstCharacter < 0 || now < firstCharacter || now - firstCharacter > InputWindowMilliseconds || text.Length == 0) {
          InvalidateCore(); return;
        }
        // Retain the original first-character time, including when the buffer becomes empty.
        text.Length--;
      }
    }
    // Virtual-key values are the standard Windows VK constants, kept numeric to remain portable.
    public static bool IsModifier(int key) {
      return key == 0x10 || key == 0x11 || key == 0x12 || (key >= 0xA0 && key <= 0xA5);
    }
    public void PhysicalKey(AutoDotTarget current, int key, bool down, bool ctrl, bool shift, bool alt, bool win) {
      lock (gate) {
        if (positioningDepth > 0 && positioningToken == execution) {
          // Releasing the triggering Shift/Space while Ctrl+F owns focus is not new input.
          if (!down && AcceptPositioningFocus(current)) return;
          if (down) InvalidateCore();
        }
        ObserveTarget(current);
        if (!down || IsModifier(key)) return;
        if (shift && key == 0x20 && !ctrl && !alt && !win) return;
        if (execution != 0) { InvalidateCore(); return; }
        if (ctrl && !shift && !alt && !win && key == 0x56) return;
        if (ctrl || alt || win || shift || key == 0x5B || key == 0x5C) InvalidateCore();
      }
    }
    public void DeliveredKey(AutoDotTarget current, int key, bool down, bool manual,
                             bool ctrl, bool shift, bool alt, bool win, long now) {
      lock (gate) {
        if (!manual || !down || IsModifier(key)) return;
        ObserveTarget(current);
        if (shift && key == 0x20 && !ctrl && !alt && !win) return;
        if (execution != 0) { InvalidateCore(); return; }
        if (ctrl && !shift && !alt && !win && key == 0x56) { Start(current); return; }
        if (ctrl || shift || alt || win) { InvalidateCore(); return; }
        if (key >= 0x23 && key <= 0x28) { Start(current); return; } // End/Home/arrows
        if (key == 0x08) { Backspace(current, now); return; }
        string value = null;
        if (key >= 0x41 && key <= 0x5A) value = ((char)(key + 32)).ToString();
        else if (key >= 0x30 && key <= 0x39) value = ((char)key).ToString();
        else if (key >= 0x60 && key <= 0x69) value = ((char)(key - 0x60 + 0x30)).ToString();
        else if (key == 0xBD || key == 0x6D) value = "-";
        else if (key == 0x20) value = " ";
        else if (key == 0xBE || key == 0x6E) value = ".";
        if (value == null) InvalidateCore();
        else Append(current, value, now);
      }
    }
    public long Begin(AutoDotTarget current, long now, out string suffix) {
      lock (gate) {
        suffix = ready && execution == 0 && current.IsValid && target.Equals(current) &&
                 firstCharacter >= 0 && now >= firstCharacter && now - firstCharacter <= InputWindowMilliseconds
                 ? text.ToString() : "";
        InvalidateCore();
        positioningToken = 0;
        positioningDepth = 0;
        execution = ++generation;
        target = current;
        executionValid = current.IsValid;
        return execution;
      }
    }
    public bool EnterPositioning(long token, AutoDotTarget current) {
      lock (gate) {
        if (!IsExecutionValid(token, current)) return false;
        positioningToken = token;
        positioningDepth++;
        return true;
      }
    }
    // Only the scoped, known Ctrl+F/Escape positioning path may temporarily move child focus.
    // It never permits foreground/thread/generation changes or restores a cancelled execution.
    public bool AcceptPositioningFocus(AutoDotTarget current) {
      lock (gate) {
        return positioningDepth > 0 && positioningToken != 0 && positioningToken == execution &&
          executionValid && current.Foreground != IntPtr.Zero && current.Foreground == target.Foreground &&
          current.Thread == target.Thread && current.FocusGeneration == target.FocusGeneration;
      }
    }
    public void ExitPositioning(long token, AutoDotTarget current) {
      lock (gate) {
        if (token == 0 || positioningToken != token || execution != token || positioningDepth == 0) return;
        positioningDepth--;
        if (positioningDepth > 0) return;
        positioningToken = 0;
        if (!current.IsValid || !target.Equals(current)) InvalidateCore();
      }
    }
    public void ManualMouseActivity() {
      lock (gate) if (positioningDepth > 0) InvalidateCore();
    }
    // Revalidate a captured suffix immediately before applying it, not just when dispatch starts.
    public bool IsExecutionValid(long token, AutoDotTarget current) {
      lock (gate) {
        if (!current.IsValid || !target.Equals(current)) InvalidateCore();
        return token != 0 && token == execution && executionValid;
      }
    }
    public void Complete(long token, bool success, AutoDotTarget current) {
      lock (gate) {
        if (token == 0 || token != execution) return;
        var canStart = success && executionValid && current.IsValid && target.Equals(current);
        execution = 0;
        positioningToken = 0;
        positioningDepth = 0;
        InvalidateCore();
        if (canStart) { target = current; ready = true; }
      }
    }
  }
}
