using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using FastContracts;

namespace FastBroker {
  public static partial class CoreClient {
    /// <summary>Prepares a whole execution batch and validates every selection before any effect occurs.</summary>
    public static InputStepResponse PrepareInputSteps(InputStepRequest request) {
      if (request == null || !request.IsValid()) throw new ArgumentException("Invalid input steps.");
      var response = Call<InputStepRequest, InputStepResponse>(ProtocolOperation.InputSteps, request);
      ValidateInputSteps(request, response);
      return response;
    }

    /// <summary>Checks source authority; no reply can introduce script text or an unbound repeat count.</summary>
    public static void ValidateInputSteps(InputStepRequest request, InputStepResponse response) {
      if (request == null || !request.IsValid() || response?.Steps == null ||
          response.Steps.Length != request.Commands.Length) throw new InvalidDataException("Invalid input step result.");
      for (var i = 0; i < response.Steps.Length; i++) {
        var step = response.Steps[i];
        var source = request.Commands[i];
        var command = source.Trim();
        if (step == null || step.Defaults == null || step.ArgumentSlots == null || step.Count < 0 ||
            step.Defaults.Length > command.Length || step.ArgumentSlots.Length > command.Length ||
            step.CountSuffixStart < -1 || step.CountSuffixStart > command.Length ||
            step.Copy != Regex.IsMatch(command.ToUpper(), @"^\s*COPY") ||
            step.ShiftSpace != Regex.IsMatch(source.ToLower(), @"(\r?\n|^)\s*shift\s+space\s*(\r?\n|$)"))
          throw new InvalidDataException("Invalid input step fields.");
        if (step.Skip != (!step.ShiftSpace && (string.IsNullOrWhiteSpace(source) || command.StartsWith("//"))))
          throw new InvalidDataException("Unbound step classification.");
        // A repetition suffix must be consumed as syntax, never passed through as a different primitive.
        if (!step.Copy && !step.Skip && !step.ShiftSpace) {
          var suffix = Regex.Match(command, @"[ 　]\((?<count>\d+)\)$");
          var validCount = suffix.Success && int.TryParse(suffix.Groups["count"].Value, out _);
          var invalidCount = suffix.Success ? !validCount : Regex.IsMatch(command, @" \(.+\)$");
          if (step.InvalidCount != invalidCount ||
              step.CountSuffixStart != (validCount ? suffix.Index + 1 : -1))
            throw new InvalidDataException("Unbound repetition syntax.");
        } else if (step.InvalidCount || step.CountSuffixStart != -1)
          throw new InvalidDataException("Unexpected repetition syntax.");
        if (step.CountSuffixStart >= 0) {
          var at = step.CountSuffixStart;
          if (step.Copy || at == 0 || (command[at - 1] != ' ' && command[at - 1] != '　') ||
              !Regex.IsMatch(command.Substring(at), @"^\(\d+\)$") ||
              !int.TryParse(command.Substring(at + 1, command.Length - at - 2), out var count) || count != step.Count)
            throw new InvalidDataException("Unbound repetition count.");
          command = command.Substring(0, at);
        } else if (step.Count != 1) throw new InvalidDataException("Unbound repetition count.");
        if (step.ArgumentMode == InputArgumentMode.None) {
          if (step.Defaults.Length != 0 || step.ArgumentSlots.Length != 0 || step.CountLeft != -1 || step.HasTab)
            throw new InvalidDataException("Unexpected argument edits.");
          continue;
        }
        if (!request.IsShortcut) throw new InvalidDataException("Argument editing not authorized.");
        if (step.ArgumentMode == InputArgumentMode.Defaults) {
          if (step.Defaults.Length == 0 || step.ArgumentSlots.Length != 0 || step.CountLeft != -1 || step.HasTab)
            throw new InvalidDataException("Invalid default edits.");
          var end = 0;
          foreach (var span in step.Defaults) {
            if (span == null || span.Start < end || span.Length < 5 || span.Start > command.Length - span.Length ||
                span.ValueStart != span.Start + 4 || span.ValueLength != span.Length - 5 ||
                command.Substring(span.Start, 4) != "{<>|" || command[span.Start + span.Length - 1] != '}' ||
                command.Substring(span.ValueStart, span.ValueLength).IndexOfAny(new[] { '\n', '}' }) >= 0)
              throw new InvalidDataException("Default fragment is not source-bound.");
            end = span.Start + span.Length;
          }
        } else if (step.ArgumentMode == InputArgumentMode.Argument || step.ArgumentMode == InputArgumentMode.EndMarkers) {
          if (step.Defaults.Length != 0 || step.ArgumentSlots.Length == 0)
            throw new InvalidDataException("Invalid argument slots.");
          var end = 0;
          foreach (var at in step.ArgumentSlots) {
            if (at < end || at > command.Length - 2 || command.Substring(at, 2) != "<>")
              throw new InvalidDataException("Argument slot is not source-bound.");
            end = at + 2;
          }
          if (step.ArgumentMode == InputArgumentMode.Argument) {
            if (step.ArgumentSlots.Length != 1 || step.CountLeft != command.Length - step.ArgumentSlots[0] - 3 ||
                step.HasTab != (request.IsTerminal && request.ArgumentsEndSpace))
              throw new InvalidDataException("Invalid caret decision.");
          } else if (step.CountLeft != -1 || step.HasTab) throw new InvalidDataException("Invalid end-marker decision.");
        } else throw new InvalidDataException("Unknown argument decision.");
      }
    }

    /// <summary>Applies already validated selections to this invocation's original text and private arguments.</summary>
    public static string ApplyInputStep(string source, InputStepDecision step, string arguments) {
      var command = source.Trim();
      if (step.CountSuffixStart >= 0) command = command.Substring(0, step.CountSuffixStart);
      if (step.ArgumentMode == InputArgumentMode.Defaults) {
        foreach (var span in step.Defaults.Reverse())
          command = command.Substring(0, span.Start) + command.Substring(span.ValueStart, span.ValueLength) +
            command.Substring(span.Start + span.Length);
      } else {
        foreach (var at in step.ArgumentSlots.Reverse())
          command = command.Substring(0, at) +
            (step.ArgumentMode == InputArgumentMode.Argument ? arguments?.TrimEnd() ?? "[[end]]" : "[[end]]") +
            command.Substring(at + 2);
      }
      return command;
    }
  }
}
