using System;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace fast {
  /// <summary>Owns a detached copy of the latest manually copied text, files or image.</summary>
  internal static class ManualClipboard {
    private static DataObject saved;
    private static Image savedImage;
    private static MemoryStream savedDropEffect;
    private static uint automaticSequence;

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    internal static uint SequenceNumber { get { return GetClipboardSequenceNumber(); } }

    /// <summary>Recognizes our own clipboard writes even when their notification is delayed.</summary>
    internal static bool IsAutomaticWrite {
      get { return automaticSequence != 0 && automaticSequence == GetClipboardSequenceNumber(); }
    }

    /// <summary>Reports whether a manual clipboard target has been recorded.</summary>
    internal static bool HasValue {
      get {
        return saved != null && (savedImage != null || saved.GetDataPresent(DataFormats.FileDrop) ||
          !string.IsNullOrWhiteSpace(MainWindow.copyTextManual));
      }
    }

    /// <summary>Replaces the saved target with explicitly supplied manual text.</summary>
    internal static void SetText(string text) {
      F.ClipThread(() => {
        var data = text == null ? null : new DataObject();
        if (data != null) data.SetData(DataFormats.UnicodeText, text);
        Replace(data, null, null);
      });
    }

    /// <summary>Captures supported formats on the clipboard STA after a physical copy notification.</summary>
    internal static void Capture() {
      var source = Clipboard.GetDataObject();
      if (source == null) return;
      var data = new DataObject();
      Image image = null;
      MemoryStream dropEffect = null;
      try {
        if (source.GetDataPresent(DataFormats.FileDrop)) {
          var files = source.GetData(DataFormats.FileDrop) as string[];
          if (files == null || files.Length == 0) return;
          data.SetData(DataFormats.FileDrop, (string[])files.Clone());
          // Shell cut/copy intent is part of a file clipboard item.
          var effect = source.GetData("Preferred DropEffect") as MemoryStream;
          if (effect != null) {
            dropEffect = new MemoryStream(effect.ToArray());
            data.SetData("Preferred DropEffect", dropEffect);
          }
          MainWindow.copyTextManual = null;
        } else if (source.GetDataPresent(DataFormats.Bitmap)) {
          using (var original = source.GetData(DataFormats.Bitmap) as Image) {
            if (original == null) return;
            image = new Bitmap(original);
          }
          data.SetImage(image);
          MainWindow.copyTextManual = null;
        } else {
          var text = source.GetData(DataFormats.UnicodeText) as string;
          if (string.IsNullOrWhiteSpace(text)) return;
          data.SetText(text);
          MainWindow.copyTextManual = text;
        }
        Replace(data, image, dropEffect);
        image = null;
        dropEffect = null;
      } finally {
        if (image != null) image.Dispose();
        if (dropEffect != null) dropEffect.Dispose();
      }
    }

    /// <summary>Releases the previous detached media after installing its replacement.</summary>
    private static void Replace(DataObject data, Image image, MemoryStream dropEffect) {
      var previousImage = savedImage;
      var previousEffect = savedDropEffect;
      saved = data;
      savedImage = image;
      savedDropEffect = dropEffect;
      if (previousImage != null) previousImage.Dispose();
      if (previousEffect != null) previousEffect.Dispose();
    }

    /// <summary>Marks programmatic clipboard writes using the existing automatic-copy gates.</summary>
    internal static void MarkAutomaticWrite() {
      MainWindow.LastClipTime = DateTime.MinValue;
      MainWindow.timeAutoCopyText = DateTime.Now;
      automaticSequence = GetClipboardSequenceNumber();
    }

    /// <summary>Restores the recorded manual target without classifying it as a new manual copy.</summary>
    internal static void Restore() {
      F.ClipThread(() => {
        RestoreCore();
      });
    }

    /// <summary>Restores a temporary paste only while its exact clipboard write is still current.</summary>
    internal static bool RestoreIfSequence(uint expectedSequence) {
      var restored = false;
      F.ClipThread(() => {
        if (expectedSequence != 0 && expectedSequence == GetClipboardSequenceNumber())
          restored = RestoreCore();
      });
      return restored;
    }

    private static bool RestoreCore() {
      if (saved == null) return false;
      MarkAutomaticWrite();
      try {
        if (savedDropEffect != null) savedDropEffect.Position = 0;
        Clipboard.SetDataObject(saved, true);
        return true;
      } catch (Exception e) {
        Log.Error("Clipboard restore failed: " + e.GetType().Name);
        return false;
      } finally {
        MarkAutomaticWrite();
      }
    }
  }
}
