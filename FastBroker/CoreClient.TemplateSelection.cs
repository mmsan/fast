using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using FastContracts;

namespace FastBroker {
  public static partial class CoreClient {
    private static readonly TimeSpan TemplateTimeout = TimeSpan.FromMilliseconds(100);
    private static readonly Regex TemplateEscapeLeft = new Regex(@"\{(?!(([&|!()]*\d+[&|!()]*)+\?|!?\?|!))", RegexOptions.None, TemplateTimeout);
    private static readonly Regex TemplateEscapeRight = new Regex(@"(?<=__big_left__)(.*?)\}", RegexOptions.None, TemplateTimeout);
    private static readonly Regex TemplateBranch = new Regex(@"\{(?<index>(([&|!()]*\d+[&|!()]*)+)\?|!?\?|!)(?<value>[\s\S]*?)\}", RegexOptions.None, TemplateTimeout);
    private static readonly Regex TemplateNumber = new Regex(@"(\{|__big_left__)\/?d2?(\|(?<def>.*?))?(\}|__big_right__)", RegexOptions.None, TemplateTimeout);

    /// <summary>Replays Core decisions only when each edit covers a complete original grammar token.</summary>
    public static string SelectTemplate(TemplateSelectionRequest request) {
      ValidateTemplateRequest(request);
      var response = Call<TemplateSelectionRequest, TemplateSelectionResponse>(ProtocolOperation.TemplateSelection, request);
      return ValidateAndApplyTemplate(request, response);
    }

    /// <summary>Checks host-formatted number strings before they cross the Core boundary.</summary>
    private static void ValidateTemplateRequest(TemplateSelectionRequest request) {
      if (request == null || !request.IsValid() ||
          request.FirstNumberText != (request.FirstNumber?.ToString() ?? "") ||
          request.SecondNumberText != (request.SecondNumber?.ToString() ?? ""))
        throw new ArgumentException("Invalid template request.", nameof(request));
    }

    /// <summary>Checks a supplied rewrite trace without requiring a live Core call.</summary>
    public static string ValidateAndApplyTemplate(TemplateSelectionRequest request, TemplateSelectionResponse response) {
      ValidateTemplateRequest(request);
      if (response == null || response.Error != null || response.Edits == null)
        throw new InvalidDataException("Invalid Core template selection.");
      try {
        var executor = TemplateEscapeLeft.Replace(request.Template, "__big_left__");
        executor = TemplateEscapeRight.Replace(executor, "$1__big_right__");
        var escaped = executor != request.Template;
        var count = 0;
        executor = ReplayTemplateEdits(executor, request, response.Edits, 0, ref count, Stopwatch.StartNew());
        if (escaped) executor = executor.Replace("__big_left__", "{").Replace("__big_right__", "}");
        if (executor.Length > TemplateSelectionRequest.MaxTemplateLength * 16)
          throw new InvalidDataException("Selected template is too long.");
        return executor;
      } catch (RegexMatchTimeoutException) {
        throw new InvalidDataException("Template grammar timed out.");
      }
    }

    /// <summary>Validates and applies a bounded sequence of full branch or numeric rewrites.</summary>
    private static string ReplayTemplateEdits(string executor, TemplateSelectionRequest request,
      List<TemplateSelectionEdit> edits, int depth, ref int count, Stopwatch timer) {
      if (depth > 64 || edits == null || edits.Count > 4096)
        throw new InvalidDataException("Invalid template edit depth or count.");
      foreach (var edit in edits) {
        if (++count > 4096 || timer.ElapsedMilliseconds > 2000 || edit == null || edit.Start < 0 || edit.Length <= 0 ||
            edit.Start > executor.Length - edit.Length || edit.Kind < TemplateSelectionEditKind.Branch ||
            edit.Kind > TemplateSelectionEditKind.Number)
          throw new InvalidDataException("Invalid template edit range.");
        string replacement;
        if (edit.Kind == TemplateSelectionEditKind.Branch) {
          if (edit.Children != null || edit.NumberIndex != 0 || edit.NumberKind != TemplateNumberKind.Value)
            throw new InvalidDataException("Invalid branch edit fields.");
          var match = TemplateBranch.Match(executor, edit.Start);
          if (!match.Success || match.Index != edit.Start || match.Length != edit.Length)
            throw new InvalidDataException("Branch edit does not cover a complete branch.");
          replacement = edit.Keep ? match.Groups["value"].Value : "";
        } else if (edit.Kind == TemplateSelectionEditKind.Child) {
          if (edit.Keep || edit.NumberIndex != 0 || edit.NumberKind != TemplateNumberKind.Value ||
              edit.Children == null || edit.Children.Count == 0 || edit.Start == 0 || executor[edit.Start - 1] != '{')
            throw new InvalidDataException("Invalid nested branch edit.");
          var parent = TemplateBranch.Match(executor, edit.Start - 1);
          if (!parent.Success || parent.Index != edit.Start - 1 || parent.Length != edit.Length + 1)
            throw new InvalidDataException("Nested edit is outside a complete branch.");
          replacement = ReplayTemplateEdits(executor.Substring(edit.Start, edit.Length), request,
            edit.Children, depth + 1, ref count, timer);
        } else {
          if (!request.Name.Contains("/d") || edit.Keep || edit.Children != null ||
              edit.NumberIndex < 0 || edit.NumberIndex > 1 ||
              (edit.NumberKind != TemplateNumberKind.Value && edit.NumberKind != TemplateNumberKind.Default))
            throw new InvalidDataException("Invalid numeric edit fields.");
          var match = TemplateNumber.Match(executor, edit.Start);
          if (!match.Success || match.Index != edit.Start || match.Length != edit.Length ||
              (match.Value.Contains("2") ? 1 : 0) != edit.NumberIndex)
            throw new InvalidDataException("Numeric edit does not cover a complete placeholder.");
          var value = edit.NumberIndex == 0 ? request.FirstNumber : request.SecondNumber;
          if (edit.NumberKind == TemplateNumberKind.Value) {
            if (!value.HasValue || value.Value == double.MinValue)
              throw new InvalidDataException("Numeric value is unavailable.");
            replacement = edit.NumberIndex == 0 ? request.FirstNumberText : request.SecondNumberText;
          } else {
            var fallback = match.Groups["def"].Value;
            replacement = fallback == "" ? "田" : fallback;
          }
        }
        executor = executor.Substring(0, edit.Start) + replacement + executor.Substring(edit.Start + edit.Length);
        if (executor.Length > TemplateSelectionRequest.MaxTemplateLength * 16)
          throw new InvalidDataException("Selected template is too long.");
      }
      return executor;
    }
  }
}
