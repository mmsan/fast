using System;
using System.IO;
using FastContracts;

namespace FastBroker {
  public static partial class CoreClient {
    /// <summary>Obtains a grouping decision without sending command bodies or execution bindings.</summary>
    public static ScriptGroupResponse PrepareScriptGroups(ScriptGroupRequest request) {
      if (request == null || !request.IsValid()) throw new ArgumentException("Invalid script grouping request.");
      var result = WithLicense(context => {
        request.License = context;
        var response = Call<ScriptGroupRequest, ScriptGroupResponse>(ProtocolOperation.ScriptGroups, request);
        if (response?.License != null && response.License.Validate(LicenseSessionOperation.Inspect, context.ConfigurationHash) &&
            !response.License.AllowsExecution()) {
          if (response.Groups != null || response.InvalidDelay) throw new InvalidDataException("Invalid denied script result.");
        } else if (response?.InvalidDelay == true) {
          if (response.Groups != null) throw new InvalidDataException("Invalid failed script result.");
        } else ValidateScriptGroups(request, response);
        return response;
      }, response => response.License);
      if (result.InvalidDelay) throw new InvalidDataException("Invalid Core script groups.");
      return result;
    }

    /// <summary>Requires ordered caller-owned steps and waits tied to original numeric facts.</summary>
    public static void ValidateScriptGroups(ScriptGroupRequest request, ScriptGroupResponse response) {
      if (request == null || !request.IsValid() || response == null || response.InvalidDelay ||
          response.Groups == null || response.Groups.Length == 0 || response.Groups.Length > request.Steps.Length + 1)
        throw new InvalidDataException("Invalid Core script groups.");
      var previous = -1;
      var seen = new bool[request.Steps.Length];
      var usedDelay = new bool[request.Steps.Length];
      foreach (var group in response.Groups) {
        if (group?.Indices == null || group.Indices.Length > request.Steps.Length || group.Delay < 0)
          throw new InvalidDataException("Invalid script group fields.");
        var needsEnglish = false;
        foreach (var index in group.Indices) {
          if (index <= previous || index >= request.Steps.Length || request.Steps[index].Ignored)
            throw new InvalidDataException("Reordered or unauthorized script step.");
          previous = index;
          seen[index] = true;
          needsEnglish |= request.Steps[index].SingleKey;
        }
        if (group.NeedsEnglish != needsEnglish) throw new InvalidDataException("Unbound input-language flag.");
        if (group.DelaySource == -1) {
          if (group.Delay != 0 || group.HotkeyDefault) throw new InvalidDataException("Unbound script delay.");
        } else {
          if (group.DelaySource < 0 || group.DelaySource >= request.Steps.Length || usedDelay[group.DelaySource])
            throw new InvalidDataException("Invalid delay source.");
          usedDelay[group.DelaySource] = true;
          var fact = request.Steps[group.DelaySource];
          if (group.HotkeyDefault) {
            if (fact.HotkeyDelay == 0 || group.Delay != fact.HotkeyDelay ||
                Array.IndexOf(group.Indices, group.DelaySource) < 0)
              throw new InvalidDataException("Unbound hotkey delay.");
          } else if (!fact.Sleep || !fact.ValidDelay || group.Delay != fact.Delay)
            throw new InvalidDataException("Unbound numeric delay.");
        }
      }
      for (var i = 0; i < seen.Length; i++) {
        var fact = request.Steps[i];
        if (!seen[i] && !fact.Ignored && !(fact.Sleep && fact.ValidDelay))
          throw new InvalidDataException("Caller-owned script step omitted.");
      }
    }
  }
}
