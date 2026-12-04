using System;
using System.Collections.Generic;
using System.Linq;
using FastContracts;
using fast.loader;

namespace fast {
  internal sealed class CoreHotkeys {
    internal readonly Hotkey[] Rules;
    internal readonly List<CmdBean> Commands = new List<CmdBean>();
    internal readonly HotkeyRequest Request;
    internal readonly bool UsesTitleContext;
    internal readonly bool UsesUrlContext;
    internal readonly bool WildcardOnly;
    private readonly string windowTitle;
    private readonly bool windowLocal;

    /// <summary>Captures broker-owned rule identities and private-URL eligibility without executable payloads.</summary>
    internal CoreHotkeys(string process, bool disabled, Hotkey trigger = null, bool wildcardOnly = false,
      string windowTitle = null) {
      WildcardOnly = wildcardOnly;
      this.windowTitle = windowTitle;
      windowLocal = windowTitle != null;
      var commands = windowLocal ? HotkeyCmd.WindowHotkeyCmds : HotkeyCmd.HotkeyCmds;
      var matchingProcesses = new Dictionary<string, string>();
      Rules = commands.Keys.ToArray();
      // Include currently ineligible alternatives: a title change can alter which command wins.
      UsesTitleContext = !wildcardOnly && trigger != null && commands[trigger]
        .Where(group => RelevantProcess(group.Key, process))
        .SelectMany(group => group.Value)
        .Any(command => !string.IsNullOrEmpty(command.titleRegexp) ||
          !string.IsNullOrEmpty(command.titleRegexpNot));
      UsesUrlContext = UsesTitleContext && (process == "chrome" || process == "msedge");
      Request = new HotkeyRequest {
        Process = process,
        Disabled = disabled,
        Trigger = trigger == null ? -1 : Array.IndexOf(Rules, trigger),
        Rules = Rules.Select((rule, index) => new HotkeyRule {
          Id = index,
          Registered = rule.RegistValue != 0,
          Groups = commands[rule].Select(group => new HotkeyGroup {
            Process = group.Key,
            EligibleCommands = RelevantProcess(group.Key, process) && (!wildcardOnly || group.Key == "*")
              ? group.Value.Where(command => wildcardOnly
                  ? string.IsNullOrEmpty(command.titleRegexp) && string.IsNullOrEmpty(command.titleRegexpNot)
                  : IsTitleMatch(command, matchingProcesses)).Select(CommandToken).ToArray() : new int[0]
          }).ToArray()
        }).ToArray(),
        Scopes = (windowLocal
          ? new Dictionary<string, List<Hotkey>> { [process] = Rules.ToList() }
          : HotkeyCmd.ProcessHotkeys).Select(scope => new HotkeyScope {
          Process = scope.Key,
          Rules = scope.Value.Select(rule => Array.IndexOf(Rules, rule)).Where(id => id >= 0).ToArray()
        }).ToArray()
      };
    }

    /// <summary>Maps a command to a token valid only for this user-event snapshot.</summary>
    private int CommandToken(CmdBean command) {
      var token = Commands.IndexOf(command);
      if (token >= 0) return token;
      Commands.Add(command);
      return Commands.Count - 1;
    }

    /// <summary>Rejects malformed decisions or selections outside the triggering rule's authorized candidates.</summary>
    internal HotkeyResponse Decide() {
      if (Request.Trigger >= 0 && Request.Disabled)
        return new HotkeyResponse { Register = new int[0], Unregister = new int[0] };
      HotkeyResponse response;
      try {
        if (Request.Trigger >= 0) {
          foreach (var command in Commands) {
            if (command.ModelToken == 0) command.SealModel();
          }
          Request.CommandTokens = Commands.Select(command => command.ModelToken).ToArray();
        }
        response = FastBroker.CoreClient.Hotkeys(Request);
      } catch (FastBroker.LicenseAccessException error) {
        LicenseRuntime.ShowRestriction(error.Status, error.PreviouslySubscribed);
        return new HotkeyResponse { Register = new int[0], Unregister = new int[0] };
      }
      if (response == null || !ValidRules(response.Register) || !ValidRules(response.Unregister) ||
          Request.Disabled && response.Register.Length != 0 ||
          response.Command < -1 || response.Command >= Commands.Count)
        throw new InvalidOperationException("Invalid Core hotkey decision.");
      if (response.Command >= 0 && (Request.Trigger < 0 ||
          !Request.Rules[Request.Trigger].Groups.Any(g => RelevantProcess(g.Process, Request.Process) &&
            g.EligibleCommands.Contains(response.Command))))
        throw new InvalidOperationException("Core selected an unauthorized hotkey command.");
      if (response.Register.Any(id => !Request.Scopes.Any(scope =>
          RelevantProcess(scope.Process, Request.Process) && scope.Rules.Contains(id)) ||
          !Request.Rules[id].Groups.Any(g =>
            RelevantProcess(g.Process, Request.Process) && g.EligibleCommands.Length != 0)))
        throw new InvalidOperationException("Core selected an unrelated hotkey registration.");
      return response;
    }

    /// <summary>Rechecks a selected command against the triggering rule and current open-side context.</summary>
    internal bool IsStillEligible(int token, string process) {
      if (token < 0 || token >= Commands.Count || Request.Trigger < 0 ||
          !string.Equals(process, Request.Process, StringComparison.Ordinal)) return false;
      var command = Commands[token];
      // Hotkey processes are normalized group names, not Search's raw regular-expression field.
      return Request.Rules[Request.Trigger].Groups.Any(group =>
          RelevantProcess(group.Process, process) && group.EligibleCommands.Contains(token)) &&
        (WildcardOnly || IsTitleMatch(command));
    }

    /// <summary>Checks local scopes against the host title rather than the retained external context.</summary>
    private bool IsTitleMatch(CmdBean command, Dictionary<string, string> matchingProcesses = null) {
      if (!windowLocal) return Search.isTitleMatch(command, matchingProcesses);
      return (string.IsNullOrEmpty(command.titleRegexp) ||
          System.Text.RegularExpressions.Regex.IsMatch(windowTitle, command.titleRegexp)) &&
        (string.IsNullOrEmpty(command.titleRegexpNot) ||
          !System.Text.RegularExpressions.Regex.IsMatch(windowTitle, command.titleRegexpNot));
    }

    /// <summary>Limits OS actions to scopes authorized by the broker's foreground snapshot.</summary>
    private static bool RelevantProcess(string scope, string process) {
      return scope == "*" || scope == process ||
        scope == "idea64" && (process == "clion64" || process == "studio64");
    }

    /// <summary>Bounds registration decisions to the immutable snapshot and rejects duplicate IDs.</summary>
    private bool ValidRules(int[] ids) {
      return ids != null && ids.Length <= Rules.Length && ids.Distinct().Count() == ids.Length &&
             ids.All(id => id >= 0 && id < Rules.Length);
    }
  }
}
