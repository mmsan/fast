using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using FastContracts;

namespace FastBroker {
  /// <summary>Keeps formula parsing and TeX local while Core lays out ordinary opaque image slots.</summary>
  internal sealed class MarkdownFormulaInput {
    private readonly Dictionary<string, string> sources = new Dictionary<string, string>(StringComparer.Ordinal);
    private readonly string prefix;
    private readonly Regex literalSlots;
    private readonly Dictionary<string, int> imageTargets;
    private readonly Dictionary<string, int> linkTargets;

    internal MarkdownRequest Request { get; }
    internal bool HasFormulas => sources.Count != 0;

    internal MarkdownFormulaInput(MarkdownRequest original) {
      Request = original;
      if (original.Operation != MarkdownOperation.Render) return;
      var matches = MarkdownOutput.SourceFormulas(original.Text);
      if (matches.Length == 0) return;
      if (matches.Length > 4096) throw new InvalidDataException("Too many Markdown formulas.");
      imageTargets = IndexTargets(original.ImageTargets);
      linkTargets = IndexTargets(original.LinkTargets);
      do { prefix = "mdformula" + Guid.NewGuid().ToString("N") + "_"; }
      while (original.Text.Contains(prefix));
      literalSlots = new Regex(@"!\[\]\((?<slot>" + Regex.Escape(prefix) + @"[0-9]+\.png)\)", RegexOptions.CultureInvariant);
      var text = new StringBuilder();
      int offset = 0;
      foreach (Match match in matches) {
        string slot = prefix + sources.Count.ToString(CultureInfo.InvariantCulture) + ".png";
        sources.Add(slot, match.Value);
        text.Append(original.Text, offset, match.Index - offset).Append("![](").Append(slot).Append(")");
        offset = match.Index + match.Length;
      }
      text.Append(original.Text, offset, original.Text.Length - offset);
      Request = MarkdownOutput.Prepare(new MarkdownRequest {
        Operation = original.Operation, Text = text.ToString(), FontSize = original.FontSize,
        MarginLeft = original.MarginLeft, IsAccurate = original.IsAccurate, ImagePrefix = original.ImagePrefix
      });
    }

    /// <summary>Restores only local source tokens after the ordinary image response has passed validation.</summary>
    internal void Restore(MarkdownResponse response) {
      if (!HasFormulas) return;
      if (response.Formulas.Count != 0) throw new InvalidDataException("Unexpected Core formula output.");
      var formulaNames = new Dictionary<string, int>(StringComparer.Ordinal);
      var images = new List<MarkdownImage>();
      foreach (var image in response.Images) {
        string target = MarkdownOutput.HtmlDecodeOnce(image.Url);
        if (sources.TryGetValue(target, out string source)) {
          formulaNames.Add(image.Name, response.Formulas.Count);
          response.Formulas.Add(new MarkdownFormula {
            Name = image.Name, SourceText = MarkdownOutput.EscapeSource(source),
            Latex = MarkdownOutput.EscapeSource(MarkdownOutput.FormulaLatex(source))
          });
        } else {
          image.TargetId = OriginalTarget(imageTargets, target);
          images.Add(image);
        }
      }
      response.Images = images;
      var oldBodies = response.CopyBodies;
      var bodies = new List<string>();
      var bodyIds = new Dictionary<string, int>(StringComparer.Ordinal);
      var copyIds = new int[oldBodies.Count];
      for (int i = 0; i < oldBodies.Count; i++) {
        string body = RestoreLiteral(oldBodies[i]);
        if (!bodyIds.TryGetValue(body, out int id)) {
          id = bodies.Count;
          bodyIds.Add(body, id);
          bodies.Add(body);
        }
        copyIds[i] = id;
      }
      if (response.LastCopyText != null && response.Copies.TryGetValue(response.LastCopyText, out string lastBody)) {
        response.LastCopyText = MarkdownOutput.Hash(RestoreLiteral(lastBody));
      } else response.LastCopyText = RestoreLiteral(response.LastCopyText);
      response.CopyBodies = bodies;
      response.Text = RestoreLiteral(response.Text);
      if (response.Document == null) return;
      var pending = new Stack<MarkdownNode>();
      pending.Push(response.Document);
      while (pending.Count != 0) {
        var node = pending.Pop();
        if (node.Kind == MarkdownNodeKind.Image) {
          if (formulaNames.TryGetValue(node.ResourceName, out int index)) {
            node.Kind = MarkdownNodeKind.Formula;
            node.TargetId = index;
          } else node.TargetId = OriginalTarget(imageTargets, node.Target);
          node.Target = null;
        } else if (node.Kind == MarkdownNodeKind.Link) {
          if (node.CopyId.HasValue) node.CopyId = copyIds[node.CopyId.Value];
          else node.TargetId = OriginalTarget(linkTargets, node.Target);
          node.Target = null;
        }
        node.Text = RestoreLiteral(node.Text);
        node.Tooltip = RestoreLiteral(node.Tooltip);
        foreach (var child in node.Children) pending.Push(child);
      }
    }

    private string RestoreLiteral(string value) {
      if (value == null) return null;
      value = literalSlots.Replace(value, match => sources.TryGetValue(match.Groups["slot"].Value, out string source)
        ? source : throw new InvalidDataException("Invalid Markdown formula slot."));
      if (value.Contains(prefix)) throw new InvalidDataException("Invalid Markdown formula slot.");
      return value;
    }

    private static Dictionary<string, int> IndexTargets(string[] targets) {
      var result = new Dictionary<string, int>(StringComparer.Ordinal);
      for (int i = 0; i < targets.Length; i++) result.Add(targets[i], i);
      return result;
    }

    private static int OriginalTarget(Dictionary<string, int> targets, string target) {
      if (target == null || !targets.TryGetValue(target, out int index))
        throw new InvalidDataException("Invalid Markdown resource reference.");
      return index;
    }
  }
}
