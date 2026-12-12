using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;

namespace fast {
  /// <summary>Prepares Japanese search without blocking dispatcher input and offers cancellation and retry.</summary>
  internal partial class JapaneseSearchDownloadDialog : Window {
    private static readonly HashSet<string> FailureCodes = new HashSet<string>(StringComparer.Ordinal) {
      "access", "archive", "busy", "delete", "directory", "download", "entry", "file", "identity", "inventory",
      "local", "metadata", "objects", "path", "prepare", "readiness", "size", "source"
    };
    private CancellationTokenSource cancellation;
    private bool downloading;

    /// <summary>Creates the component dialog using the application's current language and theme.</summary>
    internal JapaneseSearchDownloadDialog() {
      InitializeComponent();
      Title = TitleText.Text = I18n.T("Japanese search components");
      PurposeText.Text = I18n.T("Japanese search components are required for Japanese. Your current language stays active until preparation finishes.");
      CancelButton.Content = I18n.T("Cancel");
      RetryButton.Content = I18n.T("Retry");
      Loaded += async (_, __) => await PrepareAsync();
      Closing += Dialog_Closing;
    }

    /// <summary>Runs cache verification and download away from the UI thread and publishes bounded progress.</summary>
    private async Task PrepareAsync() {
      if (downloading) return;
      downloading = true;
      cancellation = new CancellationTokenSource();
      var token = cancellation.Token;
      CancelButton.IsEnabled = true;
      RetryButton.Visibility = Visibility.Collapsed;
      DownloadProgress.Visibility = Visibility.Visible;
      DownloadProgress.IsIndeterminate = true;
      StatusText.Text = I18n.T("Preparing Japanese search components...");
      var progress = new Progress<long>(received => {
        if (!downloading || token.IsCancellationRequested || JapaneseSearchManager.DownloadSize <= 0) return;
        DownloadProgress.IsIndeterminate = false;
        DownloadProgress.Value = Math.Min(100, received * 100.0 / JapaneseSearchManager.DownloadSize);
      });
      var lastProgress = Stopwatch.StartNew();
      try {
        await Task.Run(() => JapaneseSearchManager.PrepareAsync(token, received => {
          if (lastProgress.ElapsedMilliseconds < 100) return;
          lastProgress.Restart();
          ((IProgress<long>)progress).Report(received);
        }));
        downloading = false;
        DialogResult = true;
      } catch (OperationCanceledException) {
        downloading = false;
        DialogResult = false;
      } catch (Exception error) {
        downloading = false;
        Log.ErrorOnlyLog(FailureCode(error));
        if (token.IsCancellationRequested) { DialogResult = false; return; }
        DownloadProgress.Visibility = Visibility.Collapsed;
        StatusText.Text = I18n.T("Japanese search components could not be prepared. Check your connection and retry, or cancel to keep your current language.");
        RetryButton.Visibility = Visibility.Visible;
      } finally {
        cancellation.Dispose();
        cancellation = null;
      }
    }

    /// <summary>Preserves only fixed package diagnostic codes without logging exception contents.</summary>
    private static string FailureCode(Exception error) {
      const string prefix = "JAPANESE-SEARCH code=";
      var message = error.Message ?? "";
      var code = message.StartsWith(prefix, StringComparison.Ordinal) ? message.Substring(prefix.Length) : "prepare";
      return prefix + (FailureCodes.Contains(code) ? code : "prepare");
    }

    /// <summary>Retries only after the previous package operation has completed.</summary>
    private async void Retry_Click(object sender, RoutedEventArgs e) {
      await PrepareAsync();
    }

    /// <summary>Cancels a running operation before closing or dismisses a completed failure.</summary>
    private void Cancel_Click(object sender, RoutedEventArgs e) {
      if (downloading) {
        CancelButton.IsEnabled = false;
        cancellation.Cancel();
      } else DialogResult = false;
    }

    /// <summary>Keeps Escape available during asynchronous preparation.</summary>
    private void Dialog_PreviewKeyDown(object sender, KeyEventArgs e) {
      if (e.Key != Key.Escape) return;
      Cancel_Click(sender, e);
      e.Handled = true;
    }

    /// <summary>Waits for cancellation and lease cleanup when the window is closed during a download.</summary>
    private void Dialog_Closing(object sender, CancelEventArgs e) {
      if (!downloading) return;
      e.Cancel = true;
      CancelButton.IsEnabled = false;
      cancellation.Cancel();
    }
  }
}
