using FastContracts;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace FastBroker {
    /// <summary>Validates display output returned by the restricted Markdown renderer.</summary>
    internal static class MarkdownOutput {
        private static readonly XNamespace Presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        private static readonly XNamespace Xml = "http://www.w3.org/XML/1998/namespace";
        private static readonly XNamespace Xmlns = "http://www.w3.org/2000/xmlns/";

        private static readonly HashSet<string> Resources = new HashSet<string>(StringComparer.Ordinal) {
            "MarkdownAccentBrush", "MarkdownStrongBrush", "MarkdownMutedBrush", "MarkdownHeaderSurfaceBrush",
            "MarkdownCodeSurfaceBrush", "MarkdownLineBrush", "ConsoleTipBrush", "MarkdownBorderBrush",
            "ConsoleSuccessBrush", "ConsoleTextBrush", "ConsoleDarkSuccessBrush", "MarkdownAccentFontWeight",
            "MarkdownCodeBorderBrush", "ConsoleBorderBrush", "ConsoleOldTextBrush", "MarkdownUnderlineBrush",
            "CodeKeywordBrush", "CodeCommentBrush", "CodeStringBrush",
            "CodeFontFamily", "MarkdownLinkUnderlineBrush"
        };

        private static readonly Dictionary<string, HashSet<string>> Attributes = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal) {
            ["FlowDocument"] = Set("PagePadding", "PageWidth", "AllowDrop", "NumberSubstitution.CultureSource"),
            ["Paragraph"] = Set("Margin", "Padding", "Foreground", "Tag", "BorderBrush", "BorderThickness", "FontFamily"),
            ["Span"] = Set("xml:space", "Foreground", "FontWeight", "FontSize", "Tag", "ToolTip", "FontFamily"),
            ["LineBreak"] = Set("Tag"),
            ["Table"] = Set("xml:space", "Padding", "CellSpacing", "Margin", "BorderThickness", "Foreground", "FontFamily"),
            ["Table.Columns"] = Set(),
            ["TableColumn"] = Set("Width"),
            ["TableRowGroup"] = Set(),
            ["TableRow"] = Set(),
            ["TableCell"] = Set("TextAlignment", "Padding", "BorderBrush", "BorderThickness", "Background", "Tag", "Foreground", "FontFamily"),
            ["Hyperlink"] = Set("Foreground", "Cursor", "NavigateUri", "Style"),
            ["Hyperlink.TextDecorations"] = Set(),
            ["TextDecorationCollection"] = Set(),
            ["TextDecoration"] = Set("Location", "PenOffset", "PenOffsetUnit", "PenThicknessUnit"),
            ["TextDecoration.Pen"] = Set(),
            ["Pen"] = Set("Brush", "Thickness"),
            ["Image"] = Set("UseLayoutRounding", "RenderOptions.BitmapScalingMode", "Source", "Tag", "Name", "OpacityMask", "Stretch", "Width", "MaxWidth", "Margin", "Height", "HorizontalAlignment"),
            ["InlineUIContainer"] = Set(),
            ["BlockUIContainer"] = Set("Margin"),
            ["ContentControl"] = Set("Tag"),
            ["Border"] = Set("BorderThickness", "Height", "Margin", "Padding", "Background", "CornerRadius", "Width"),
            ["TextBlock"] = Set("FontFamily", "LineHeight", "FontSize", "xml:space")
        };

        private static readonly Regex LinkRegex = new Regex(
            @"\[(?<label>([^\n\[\]](\[[^\n]*?\])*)+?)\]\((?<url>([^\n\(\)](\([^\n]*?\))*)+?)\)(\((?<tip>([^\n\(\)](\([^\n]*?\))*)+?)\))?(?=(<|$|\r?\n|))",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly Regex ImageRegex = new Regex(@"!\[\]\((?<url>.+?)\)", RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly Regex FormulaRegex = new Regex(@"(\$\$[\s\S]+?\$\$|\$.+?\$)(?!\{)", RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly Regex CodeBlockRegex = new Regex(@"(?m)^ *(?<fence>```|')(?<type>[A-Za-z]*)[ \t]*\r?\n(?<body>[\s\S]*?)(?:\r?\n[ \t]*\k<fence>[ \t]*(?=\r?\n|$)|\z)", RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly Regex InlineCodeRegex = new Regex(@"`.+?`", RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly Regex EscapedLiteralRegex = new Regex(@"(?<!https?://\S+)!![\s\S]+?!!", RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly Regex ResourceLinkRegex = new Regex(
            @"\[(?<label>([^<>\n\[\]](\[[^<>\n]*?\])*)+?)\]\((?<url>([^<>\n\(\)](\([^<>\n]*?\))*)+?)\)(\((?<tip>([^<>\n\(\)](\([^<>\n]*?\))*)+?)\))?(?=(<|$|\r?\n|))",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly Regex AbsoluteUrlRegex = new Regex(@"\b(?:https?|file)://[^\s<>]+", RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly Regex SafeNameSuffix = new Regex(@"\A[0-9]+\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private const string FormulaScheme = "fast-formula:";
        private const string RenderOptionsNamespace = "http://schemas.microsoft.com/winfx/2006/xaml/presentation/options";

        /// <summary>Binds an implicit copy action to the adjacent rendered source code cell.</summary>
        private static bool IsCodeCopyLink(XElement link, string body) {
            XElement cell = link.Ancestors(Presentation + "TableCell").FirstOrDefault();
            if (cell == null || cell.Parent?.Elements().FirstOrDefault() != cell) return false;
            XElement next = cell.ElementsAfterSelf(Presentation + "TableCell").FirstOrDefault();
            return next != null && NormalizeWhitespace(next.Value) == NormalizeWhitespace(body);
        }

        /// <summary>Blocks implicit image loads through network shares and non-image URI schemes.</summary>
        private static bool SafeImageTarget(string target) {
            if (string.IsNullOrWhiteSpace(target) || target.StartsWith(@"\\", StringComparison.Ordinal) ||
                target.StartsWith("//", StringComparison.Ordinal)) return false;
            if (Uri.TryCreate(target, UriKind.Absolute, out Uri uri)) {
                if (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) return true;
                return uri.Scheme == Uri.UriSchemeFile && !uri.IsUnc;
            }
            return !target.Contains(":");
        }

        /// <summary>Snapshots original input and derives deterministic address tables before Core is called.</summary>
        public static MarkdownRequest Prepare(MarkdownRequest request) {
            if (request == null || !request.Validate()) throw new ArgumentException("Invalid Markdown request.");
            var prepared = new MarkdownRequest {
                Operation = request.Operation, Text = request.Text, Texts = request.Texts?.ToArray(),
                FontSize = request.FontSize, MarginLeft = request.MarginLeft,
                IsAccurate = request.IsAccurate, ImagePrefix = request.ImagePrefix
            };
            if (request.Operation == MarkdownOperation.Render) {
                var targets = SourceActionTargets(request.Text);
                foreach (Match token in Regex.Matches(request.Text, @"(?<=\s|^)(\*\*\*?[A-Za-z\d=+/]{20,})(?!\*\*)(?=\s|$)"))
                    targets.Add("@copy " + token.Value);
                // Oversized candidates may occur in literal text; they cannot become valid action nodes.
                prepared.LinkTargets = targets.Where(value => value.Length <= 32768)
                    .OrderBy(value => value, StringComparer.Ordinal).ToArray();
                prepared.ImageTargets = ImageRegex.Matches(request.Text).Cast<Match>()
                    .Select(match => match.Groups["url"].Value).Where(value => value.Length <= 32768).Distinct(StringComparer.Ordinal)
                    .OrderBy(value => value, StringComparer.Ordinal).ToArray();
            }
            if (!prepared.Validate()) throw new InvalidDataException("Invalid Markdown resources.");
            return prepared;
        }

        /// <summary>Rejects malformed or unauthorized Markdown output before the host parses or applies it.</summary>
        public static void Validate(MarkdownRequest request, MarkdownResponse response) {
            if (request == null || response == null || !response.Validate(request)) Fail();

            switch (request.Operation) {
                case MarkdownOperation.Render:
                    ValidateRender(request, response);
                    return;
                case MarkdownOperation.Decode:
                    if (!string.Equals(response.Text, Decode(request.Text), StringComparison.Ordinal)) Fail();
                    return;
                case MarkdownOperation.Indent:
                    ValidateIndent(request.Text, response.Text);
                    return;
                case MarkdownOperation.Widths:
                case MarkdownOperation.WideCharacters:
                    return;
                default:
                    Fail();
                    return;
            }
        }

        /// <summary>Checks or normalizes one bounded display-only part of the Markdown response.</summary>
        private static void ValidateRender(MarkdownRequest request, MarkdownResponse response) {
            response.DisplayText = null;
            // Derive authority from original input, never from returned fields or caller-supplied tables.
            var resources = Prepare(request);
            string resourceText = MaskLiteralResourceText(request.Text);
            string imageResourceText = MaskResourceLinkParts(resourceText);
            var eligibleImageUrls = new HashSet<string>(ImageRegex.Matches(imageResourceText).Cast<Match>()
                .Select(match => match.Groups["url"].Value), StringComparer.Ordinal);
            var eligibleFormulas = SourceFormulas(request.Text);
            BindResources(resources, response);
            if (response.Document == null) {
                string literal = Regex.IsMatch(request.Text, @"^.*__txt__")
                    ? Regex.Replace(request.Text, @"(?<=^.*)__txt__", "") : request.Text;
                if (response.Text != literal || response.Images.Count != 0 || response.Formulas.Count != 0 ||
                    response.Copies.Count != 0 || response.LastCopyText != null || response.HasLoading) Fail();
                response.DisplayText = response.Text;
                return;
            }
            var display = MarkdownDocumentWriter.Write(response.Document);
            XDocument document = ParseXml(display);
            XElement root = document.Root;
            if (root == null || root.Name != Presentation + "FlowDocument") Fail();

            var links = new HashSet<string>(resources.LinkTargets, StringComparer.Ordinal);
            var imageUrls = new HashSet<string>(resources.ImageTargets, StringComparer.Ordinal);
            var sourceLines = request.Text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
            var imageByName = new Dictionary<string, MarkdownImage>(StringComparer.Ordinal);
            foreach (MarkdownImage image in response.Images) {
                var url = HtmlDecodeOnce(image.Url);
                if (!HasGeneratedName(request.ImagePrefix, image.Name) || !imageUrls.Contains(url) ||
                    !eligibleImageUrls.Contains(url) || !SafeImageTarget(url) ||
                    imageByName.ContainsKey(image.Name)) Fail();
                if (image.TrackWidth && image.Line != "" &&
                    !sourceLines.Any(line => line.Contains("(" + url + ")") && line == image.Line)) Fail();
                imageByName.Add(image.Name, image);
            }

            var formulaByName = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < response.Formulas.Count; i++) {
                MarkdownFormula formula = response.Formulas[i];
                Match sourceFormula = eligibleFormulas.FirstOrDefault(match =>
                    HtmlDecodeOnce(formula.SourceText) == match.Value &&
                    HtmlDecodeOnce(formula.Latex) == FormulaLatex(match.Value));
                if (!HasGeneratedName(request.ImagePrefix, formula.Name) || formulaByName.ContainsKey(formula.Name) ||
                    imageByName.ContainsKey(formula.Name) ||
                    (formula.SourceText != "$" + formula.Latex + "$" && formula.SourceText != "$$" + formula.Latex + "$$") ||
                    sourceFormula == null) Fail();
                // The MathJax adapter receives only the host-normalized original formula text.
                formula.SourceText = EscapeSource(sourceFormula.Value);
                formula.Latex = EscapeSource(FormulaLatex(sourceFormula.Value));
                formulaByName.Add(formula.Name, i);
            }

            foreach (var link in root.Descendants(Presentation + "Hyperlink")) {
                string target = (string)link.Attribute("NavigateUri");
                if (target == null) Fail();
                if (links.Contains(target)) continue;
                if (!target.StartsWith("@copy ", StringComparison.Ordinal) ||
                    !response.Copies.TryGetValue(target.Substring(6), out string body) ||
                    link.Value.Trim() != "\ue6e5" || !IsCodeCopyLink(link, body)) Fail();
            }
            if (response.LastCopyText != null && !links.Contains("@copy " + HtmlDecodeOnce(response.LastCopyText)) &&
                !IsAuthorizedLastCopy(request.Text, response, response.LastCopyText)) Fail();

            int imageCount = 0;
            int formulaImageCount = 0;
            foreach (XElement element in root.DescendantsAndSelf()) {
                ValidateElement(element, root, links, imageUrls, imageByName, formulaByName,
                    response, request.Text, ref imageCount, ref formulaImageCount);
            }
            if (imageCount != response.Images.Count || formulaImageCount != response.Formulas.Count) Fail();
            response.DisplayText = display;
        }

        /// <summary>Returns original Markdown with literal code and escaped spans blanked for resource discovery.</summary>
        private static string MaskLiteralResourceText(string source) {
            char[] characters = source.ToCharArray();
            foreach (Match block in CodeBlockRegex.Matches(source)) {
                string type = block.Groups["type"].Value;
                if (type.Length == 0 || type == "grey" || type == "gray" || type == "hide") continue;
                MaskRange(characters, block.Index, block.Length);
            }

            string masked = new string(characters);
            foreach (Match inline in InlineCodeRegex.Matches(masked)) MaskRange(characters, inline.Index, inline.Length);
            masked = new string(characters);
            foreach (Match literal in EscapedLiteralRegex.Matches(masked)) MaskRange(characters, literal.Index, literal.Length);
            return new string(characters);
        }

        /// <summary>Blanks link destinations and tips while retaining their visible labels.</summary>
        private static string MaskResourceLinkParts(string source) {
            char[] characters = source.ToCharArray();
            foreach (Match link in ResourceLinkRegex.Matches(source)) {
                MaskRange(characters, link.Groups["url"].Index, link.Groups["url"].Length);
                if (link.Groups["tip"].Success)
                    MaskRange(characters, link.Groups["tip"].Index, link.Groups["tip"].Length);
            }
            return new string(characters);
        }

        /// <summary>Blanks one literal range while preserving line boundaries and source offsets.</summary>
        private static void MaskRange(char[] characters, int start, int length) {
            for (int i = start; i < start + length; i++) {
                if (characters[i] != '\r' && characters[i] != '\n') characters[i] = ' ';
            }
        }

        /// <summary>Gets the inner LaTeX text from one source formula token.</summary>
        internal static string FormulaLatex(string formula) {
            return formula.StartsWith("$$", StringComparison.Ordinal)
                ? formula.Substring(2, formula.Length - 4)
                : formula.Substring(1, formula.Length - 2);
        }

        /// <summary>Finds caller-owned formula tokens, excluding literal code and resource addresses.</summary>
        internal static Match[] SourceFormulas(string source) {
            if (Regex.IsMatch(source, @"^.*__txt__")) return new Match[0];
            string resources = MaskLiteralResourceText(source);
            string formulas = MaskResourceLinkParts(resources);
            char[] characters = formulas.ToCharArray();
            foreach (Match image in ImageRegex.Matches(formulas)) MaskRange(characters, image.Index, image.Length);
            // Backtick fences are always literal code, including a fence without a language.
            foreach (Match code in CodeBlockRegex.Matches(source))
                if (code.Groups["fence"].Value == "```") MaskRange(characters, code.Index, code.Length);
            formulas = new string(characters);
            var urls = AbsoluteUrlRegex.Matches(resources).Cast<Match>().ToArray();
            return FormulaRegex.Matches(source).Cast<Match>()
                .Where(match => string.CompareOrdinal(formulas, match.Index, match.Value, 0, match.Length) == 0 &&
                    !urls.Any(url => match.Index >= url.Index && match.Index + match.Length <= url.Index + url.Length))
                .ToArray();
        }

        /// <summary>Resolves numeric references using host-owned addresses and fixed, source-checked copy actions.</summary>
        private static void BindResources(MarkdownRequest request, MarkdownResponse response) {
            response.Copies = new Dictionary<string, string>(StringComparer.Ordinal);
            var copyTargets = new string[response.CopyBodies.Count];
            var authorizedCopies = response.CopyBodies.Count == 0 ? null : SourceCopyBodies(request.Text);
            for (int i = 0; i < response.CopyBodies.Count; i++) {
                string body = response.CopyBodies[i];
                if (!authorizedCopies.Contains(body)) Fail();
                string hash = Hash(body);
                if (response.Copies.ContainsKey(hash)) Fail();
                response.Copies.Add(hash, body);
                copyTargets[i] = "@copy " + hash;
            }
            foreach (var image in response.Images) {
                image.Url = EscapeSource(Resource(request.ImageTargets, image.TargetId.Value));
                image.Line = image.TrackWidth
                    ? Regex.Matches(request.Text, @"(?<=(\r?\n|^)).*\(" + Regex.Escape(Decode(image.Url)) + @"\).*(?=(\r?\n|$))")
                        .Cast<Match>().Select(match => match.Value).FirstOrDefault() ?? ""
                    : null;
            }
            if (response.Document == null) return;
            var pending = new Stack<MarkdownNode>();
            pending.Push(response.Document);
            while (pending.Count != 0) {
                var node = pending.Pop();
                switch (node.Kind) {
                    case MarkdownNodeKind.Link:
                        node.Target = node.CopyId.HasValue ? Resource(copyTargets, node.CopyId.Value) :
                            Resource(request.LinkTargets, node.TargetId.Value);
                        break;
                    case MarkdownNodeKind.Image:
                        node.Target = Resource(request.ImageTargets, node.TargetId.Value);
                        if (!response.Images.Any(image => image.Name == node.ResourceName && image.TargetId == node.TargetId)) Fail();
                        break;
                    case MarkdownNodeKind.Formula:
                        int index = node.TargetId.Value;
                        if (index >= response.Formulas.Count || response.Formulas[index].Name != node.ResourceName) Fail();
                        node.Target = FormulaScheme + index.ToString(CultureInfo.InvariantCulture);
                        break;
                }
                foreach (var child in node.Children) pending.Push(child);
            }
        }

        /// <summary>Rejects missing or out-of-range references without treating them as literal addresses.</summary>
        private static string Resource(string[] values, int index) {
            if (values == null || index < 0 || index >= values.Length) Fail();
            return values[index];
        }

        /// <summary>Preserves the image adapter's existing escaped metadata representation.</summary>
        internal static string EscapeSource(string value) {
            return value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
        }

        /// <summary>Checks or normalizes one bounded display-only part of the Markdown response.</summary>
        private static void ValidateElement(XElement element, XElement root, HashSet<string> links,
            HashSet<string> imageUrls, Dictionary<string, MarkdownImage> images,
            Dictionary<string, int> formulas, MarkdownResponse response, string source,
            ref int imageCount, ref int formulaImageCount) {
            if (element.Name.Namespace != Presentation) Fail();
            HashSet<string> allowed;
            if (!Attributes.TryGetValue(element.Name.LocalName, out allowed)) Fail();
            if (element.Name.LocalName == "FlowDocument" && element != root) Fail();

            foreach (XAttribute attribute in element.Attributes()) {
                if (attribute.IsNamespaceDeclaration) {
                    if (element != root || !ValidRootNamespace(attribute)) Fail();
                    continue;
                }

                string key = attribute.Name.Namespace == Xml ? "xml:" + attribute.Name.LocalName :
                    attribute.Name.Namespace == Xaml ? "x:" + attribute.Name.LocalName :
                    attribute.Name.Namespace == RenderOptionsNamespace ? "RenderOptions." + attribute.Name.LocalName :
                    attribute.Name.Namespace == XNamespace.None ? attribute.Name.LocalName : null;
                if (key == null || !allowed.Contains(key)) Fail();
                ValidateAttribute(element.Name.LocalName, key, attribute.Value, links, imageUrls, images, formulas, response);
            }

            if (element.Name.LocalName == "Image") {
                var name = (string)element.Attribute("Name");
                var imageSource = (string)element.Attribute("Source");
                if (name == null || imageSource == null || (string)element.Attribute("Tag") != imageSource) Fail();
                MarkdownImage metadata;
                int index;
                if (images.TryGetValue(name, out metadata)) {
                    if (imageSource != HtmlDecodeOnce(metadata.Url)) Fail();
                    images.Remove(name);
                    imageCount++;
                } else if (formulas.TryGetValue(name, out index)) {
                    if (imageSource != FormulaScheme + index.ToString(CultureInfo.InvariantCulture) ||
                        element.Parent?.Name != Presentation + "InlineUIContainer" || element.Parent.Elements().Count() != 1) Fail();
                    formulas.Remove(name);
                    formulaImageCount++;
                } else Fail();
            }

            foreach (XNode node in element.Nodes()) {
                if (node is XProcessingInstruction || node is XDocumentType) Fail();
            }
        }

        /// <summary>Checks or normalizes one bounded display-only part of the Markdown response.</summary>
        private static void ValidateAttribute(string element, string name, string value, HashSet<string> links,
            HashSet<string> imageUrls, Dictionary<string, MarkdownImage> images,
            Dictionary<string, int> formulas, MarkdownResponse response) {
            if (name == "NavigateUri") {
                if (value.StartsWith("{", StringComparison.Ordinal)) Fail();
                string uri = value;
                bool allowed = links.Contains(uri) ||
                    uri.StartsWith("@copy ", StringComparison.Ordinal) &&
                    (response.Copies.ContainsKey(uri.Substring(6)) || IsAuthorizedCopyValue(uri.Substring(6), response.Copies.Values));
                if (!allowed) Fail();
                return;
            }

            if (element == "Image" && (name == "Source" || name == "Tag")) {
                if (value.StartsWith("{", StringComparison.Ordinal)) Fail();
                if (value.StartsWith(FormulaScheme, StringComparison.Ordinal)) {
                    string suffix = value.Substring(FormulaScheme.Length);
                    if (!int.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out int index) ||
                        index < 0 || index >= response.Formulas.Count ||
                        !string.Equals(element, "Image", StringComparison.Ordinal)) Fail();
                } else if (!imageUrls.Contains(value)) {
                    Fail();
                }
                return;
            }

            if (name == "xml:space") {
                if (value != "preserve") Fail();
                return;
            }
            if (name == "RenderOptions.BitmapScalingMode") {
                if (value != "NearestNeighbor") Fail();
                return;
            }
            if (name == "NumberSubstitution.CultureSource") {
                if (value != "User") Fail();
                return;
            }
            if (name == "AllowDrop") {
                if (element != "FlowDocument" || value != "True") Fail();
                return;
            }
            if (name == "ToolTip") {
                if (value.StartsWith("{", StringComparison.Ordinal) && !value.StartsWith("{}", StringComparison.Ordinal)) Fail();
                return;
            }
            if (name == "Foreground" || name == "BorderBrush" || name == "Background" || name == "Brush" ||
                name == "OpacityMask") {
                if (!IsBrush(value) && !(name == "Brush" && element == "Pen" &&
                    (value == "{DynamicResource StartupLinkBrush}" || value == "{DynamicResource StartupCardLinkBrush}"))) Fail();
                return;
            }
            // Accept only fixed host-owned link styles.
            if (name == "Style") {
                if (element != "Hyperlink" || (value != "{DynamicResource MarkdownNavigationLinkStyle}" &&
                    value != "{DynamicResource StartupNavigationLinkStyle}" && value != "{DynamicResource StartupCardLinkStyle}")) Fail();
                return;
            }
            if (name == "Thickness") {
                if (element != "Pen" || (value != "1" && value != "0.5")) Fail();
                return;
            }
            if (name == "FontWeight") {
                if (value != "{DynamicResource MarkdownAccentFontWeight}") Fail();
                return;
            }
            if (name == "FontFamily") {
                if (value != "{DynamicResource CodeFontFamily}") Fail();
                return;
            }
            if (name == "Width" && element == "Image" && value == "{Binding RelativeSource={RelativeSource Self}, Path=Source.PixelWidth}") return;
            if (name == "Tag") {
                if (!IsAllowedTag(element, value)) Fail();
                return;
            }

            if (value.StartsWith("{", StringComparison.Ordinal)) Fail();

            if (name == "TextAlignment") {
                if (value != "Left" && value != "Center" && value != "Right" && value != "Justify") Fail();
                return;
            }
            if (name == "Cursor") {
                if (value != "Hand") Fail();
                return;
            }
            if (name == "Location") {
                if (value != "Underline") Fail();
                return;
            }
            if (name == "PenOffsetUnit" || name == "PenThicknessUnit") {
                if (value != "Pixel") Fail();
                return;
            }
            if (name == "UseLayoutRounding" || name == "HorizontalAlignment") {
                if (name == "UseLayoutRounding" && value == "True" || name == "HorizontalAlignment" && value == "Left") return;
                Fail();
            }
            if (name == "Stretch") {
                if (value != "Fill" && value != "Uniform") Fail();
                return;
            }
            if (name == "Margin" || name == "Padding" || name == "PagePadding" || name == "BorderThickness" || name == "CornerRadius") {
                ValidateThickness(value, name == "CornerRadius");
                return;
            }
            if (IsNumericAttribute(name)) {
                if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) ||
                    double.IsNaN(number) || double.IsInfinity(number) || Math.Abs(number) > 1000000) Fail();
                if (name == "Width" || name == "Height" || name == "MaxWidth" || name == "PageWidth" ||
                    name == "FontSize" || name == "LineHeight" || name == "CellSpacing") {
                    if (number < 0) Fail();
                }
                return;
            }

            // Fixed literal attributes whose accepted values are limited above or are plain display text.
            if (name == "Name") {
                if (!Regex.IsMatch(value, @"\A[A-Za-z_][A-Za-z0-9_]*\z", RegexOptions.CultureInvariant)) Fail();
                return;
            }
            if (value.Contains("{") && !value.StartsWith("{}", StringComparison.Ordinal)) Fail();
        }

        /// <summary>Checks or normalizes one bounded display-only part of the Markdown response.</summary>
        private static bool ValidRootNamespace(XAttribute attribute) {
            if (attribute.Name == XName.Get("xmlns")) return attribute.Value == Presentation.NamespaceName;
            if (attribute.Name == Xmlns + "x") return attribute.Value == Xaml.NamespaceName;
            if (attribute.Name == Xmlns + "fast") return attribute.Value == "clr-namespace:fast";
            return false;
        }

        /// <summary>Checks or normalizes one bounded display-only part of the Markdown response.</summary>
        private static bool IsAllowedTag(string element, string value) {
            switch (element) {
                case "Paragraph": return value == "❄" || value == "highLight";
                case "Span": return value == "❄" || value == "sep" || value == "color" || value == "noFind" || value == "important";
                case "LineBreak": return value == "❄";
                case "Table": return false;
                case "TableCell": return value == "highLight";
                case "Image": return true;
                case "ContentControl": return value == "loading";
                default: return false;
            }
        }

        /// <summary>Checks or normalizes one bounded display-only part of the Markdown response.</summary>
        private static bool IsBrush(string value) {
            if (value == "#060" || value == "#0000" || value == "#00000000" || value == "#8000" || value == "#a49d91") return true;
            if (value.StartsWith("{", StringComparison.Ordinal)) return IsResource(value);
            return false;
        }

        /// <summary>Checks or normalizes one bounded display-only part of the Markdown response.</summary>
        private static bool IsResource(string value) {
            Match match = Regex.Match(value, @"\A\{DynamicResource ([A-Za-z][A-Za-z0-9]*)\}\z", RegexOptions.CultureInvariant);
            return match.Success && Resources.Contains(match.Groups[1].Value);
        }

        /// <summary>Checks or normalizes one bounded display-only part of the Markdown response.</summary>
        private static bool IsNumericAttribute(string name) {
            return name == "PageWidth" || name == "Width" || name == "Height" || name == "MaxWidth" ||
                   name == "FontSize" || name == "LineHeight" || name == "CellSpacing" || name == "FontSize" ||
                   name == "PenOffset";
        }

        /// <summary>Checks or normalizes one bounded display-only part of the Markdown response.</summary>
        private static void ValidateThickness(string value, bool cornerRadius) {
            string[] parts = value.Split(',');
            if (parts.Length != 1 && parts.Length != 2 && parts.Length != 4) Fail();
            foreach (string part in parts) {
                if (!double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) ||
                    double.IsNaN(number) || double.IsInfinity(number) || Math.Abs(number) > 1000000 ||
                    (cornerRadius && number < 0)) Fail();
            }
        }

        /// <summary>Checks or normalizes one bounded display-only part of the Markdown response.</summary>
        private static bool HasGeneratedName(string prefix, string name) {
            return name != null && name.StartsWith(prefix, StringComparison.Ordinal) &&
                   SafeNameSuffix.IsMatch(name.Substring(prefix.Length));
        }

        /// <summary>Checks copy metadata against source-authored actions or original code bodies.</summary>
        private static bool IsAuthorizedLastCopy(string source, MarkdownResponse response, string copy) {
            return response.Copies.ContainsKey(copy) || IsAuthorizedCopyValue(copy, response.Copies.Values) ||
                SourceActionTargets(source).Contains("@copy " + copy);
        }

        /// <summary>Derives target authority without rewriting the Markdown sent to the original renderer.</summary>
        private static HashSet<string> SourceActionTargets(string source) {
            // Typed code is literal; untyped/grey/hide quote blocks are rendered as references.
            bool isLog = Regex.IsMatch(source, @"^ *\d+ *:\|");
            if (!isLog) source = CodeBlockRegex.Replace(source, match => {
                string type = match.Groups["type"].Value;
                return match.Groups["fence"].Value == "```" ||
                    type.Length != 0 && type != "grey" && type != "gray" && type != "hide"
                    ? "" : match.Value;
            });
            var literals = new Dictionary<string, string>(StringComparer.Ordinal);
            string prefix = "mdliteral" + Guid.NewGuid().ToString("N");
            string Protect(string text) {
                string key = prefix + literals.Count.ToString(CultureInfo.InvariantCulture) + "end";
                literals.Add(key, text);
                return key;
            }
            // Same ordering as handleEscape: separators, escaped literals, then link/color processing.
            if (!isLog) source = Regex.Replace(source, @"((?<!!)! !|(?<=!)! !(?=!))", _ => Protect(""));
            source = Regex.Replace(source, @"(?<!https?://\S+)!![\s\S]+?!!", match => {
                if (Regex.IsMatch(match.Value, @"^!+$")) return match.Value;
                string value = match.Value.Substring(2, match.Length - 4);
                if (!match.Value.Contains("\n")) value = value.Replace(@"\n", "\n");
                return Protect(Regex.Replace(value, @"(\r?\n[ 　]*){3,}", "\n\n"));
            });
            var targets = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match match in LinkRegex.Matches(source)) {
                string value = match.Groups["url"].Value;
                if (!IsActionTarget(value)) continue;
                value = DisplayLinkTarget(value);
                foreach (var literal in literals) value = value.Replace(literal.Key, literal.Value);
                targets.Add(value);
            }
            return targets;
        }

        /// <summary>Matches the original renderer's internal-action and URL classification.</summary>
        private static bool IsActionTarget(string value) {
            return value.StartsWith("@", StringComparison.Ordinal) ||
                Regex.IsMatch(value, @"^(?:(?:ht|f)tps?|file):\/\/\S+$") ||
                Regex.IsMatch(value,
                    @"^(((ht|f)tps?):\/\/)?([^!@#$%^&*?.\s-]([^!@#$%^&*?.\s]{0,63}[^!@#$%^&*?.\s])?\.)+[a-z]{2,6}\/?$");
        }

        /// <summary>Allows only the source link's original emphasis-stripped target.</summary>
        private static string DisplayLinkTarget(string value) {
            value = value.Replace("&", "&amp;").Replace("<", "&lt;")
                .Replace(">", "&gt;").Replace("\"", "&quot;");
            value = Regex.Replace(value, @"\*\*(?<t>[^\r\n<>]*?)\*\*", "<Span>${t}</Span>");
            value = Regex.Replace(value, @"\+\+(?<t>[^\r\n<>]*?)\+\+", "<Span>${t}</Span>");
            value = Regex.Replace(value, @"(?<!https?:)//(?<t>[^\r\n<>]*?)//", "<Span>${t}</Span>");
            return HtmlDecodeOnce(Regex.Replace(value, @"<[^>]+>", ""));
        }

        /// <summary>Derives exact code-copy bodies using only the renderer's source-to-copy normalization.</summary>
        private static HashSet<string> SourceCopyBodies(string source) {
            var copies = new HashSet<string>(StringComparer.Ordinal);
            if (Regex.IsMatch(source, @"^.*__txt__") || Regex.IsMatch(source, @"^ *\d+ *:\|")) return copies;
            source = EscapeSource(source);
            bool inCode = false, hasTag = false, hasTitle = false;
            foreach (string line in Regex.Split(source, @"\r?\n")) {
                string text = line.TrimStart();
                if (Regex.IsMatch(text, @"^###+ ")) hasTitle = true;
                if (inCode) {
                    if (Regex.IsMatch(text, @"^('|```) *(\r?\n|$)")) inCode = false;
                } else if (Regex.IsMatch(text, @"^('|```)(?!(hide\b|grey\b|gray\b|\s*$))[A-Za-z]*$")) inCode = true;
                if (!inCode && text.Contains("`")) hasTag = true;
            }
            if (hasTag) {
                source = Regex.Replace(source, @"(?<=`.+?`)(?=`.+?`)", " ");
                source = Regex.Replace(source, @"(?<=(?<pre>((\r?\n|^) *|.)))(?<tag>`(.+?)`)([ 　]*\r?\n){3,}", "${tag}\n\n");
            }
            if (hasTitle) source = Regex.Replace(source, @"\r?\n(?= *###? )", "\n\n");
            string original = source;
            source = Regex.Replace(source, @"(?<ref>```|')(?<type>([A-Za-z]+))\s*\r?\n(?<body> *?)\r?\n\s*\k<ref> *(?=(\r?\n|$))",
                "${ref}${type}\n__nullPlaceholder__${body}\n${ref}");
            bool hasEmptyBlock = source != original;
            var blocks = Regex.Matches(source,
                @"((?<pre>((?<!\r?\n *)\r?\n *|(?<=(\r?\n|^)) *(##+ .*|---+ *)|))\r?\n|^)(?<indent> *)(?<ref>```|')(?<type>[A-Za-z]*)\s*\r?\n(?<body>[\s\S]*?)(\r?\n\s*\k<ref> *( *\r?\n *)*(?=( *\r?\n(?<next>\s*(```|')[A-Za-z]*\s*\r?\n)?|$))|$)");
            foreach (Match block in blocks) {
                string type = block.Groups["ref"].Value == "```" ? "default" : block.Groups["type"].Value;
                if (type.Length == 0 || type == "hide" || type == "grey" || type == "gray") continue;
                if (type == "plaintext" || type == "text") type = "txt";
                string body = block.Groups["body"].Value;
                if (hasEmptyBlock) body = body.Replace("__nullPlaceholder__", "");
                string indent = block.Groups["indent"].Value;
                if (type != "txt" && type != "default" && indent.Length > 1 &&
                    Regex.IsMatch(body, @"\r?\n\s{0," + (indent.Length - 1) + @"}\S"))
                    body = Regex.Replace(body, @"\r?\n", "\n" + indent);
                string minimum = null;
                foreach (Match whitespace in Regex.Matches(body, @"(\r?\n|^)\s*")) {
                    if (minimum == null || whitespace.Length < minimum.Length) minimum = whitespace.Value;
                }
                if (!string.IsNullOrEmpty(minimum)) body = Regex.Replace(body, @"(\r?\n|^)" + minimum, "$1");
                copies.Add(Decode(body));
            }
            return copies;
        }

        /// <summary>Checks or normalizes one bounded display-only part of the Markdown response.</summary>
        private static bool IsAuthorizedCopyValue(string value, IEnumerable<string> copies) {
            return copies.Any(copy => string.Equals(copy, value, StringComparison.Ordinal));
        }

        /// <summary>Checks or normalizes one bounded display-only part of the Markdown response.</summary>
        private static string NormalizeWhitespace(string value) {
            return Regex.Replace(Decode(value), @"\s+", " ", RegexOptions.CultureInvariant).Trim();
        }

        /// <summary>Checks or normalizes one bounded display-only part of the Markdown response.</summary>
        internal static string Hash(string value) {
            string hashInput = string.IsNullOrWhiteSpace(value) ? "0" : value;
            using (MD5 md5 = MD5.Create()) {
                return BitConverter.ToString(md5.ComputeHash(Encoding.UTF8.GetBytes(hashInput))).Replace("-", "").ToLowerInvariant();
            }
        }

        /// <summary>Checks or normalizes one bounded display-only part of the Markdown response.</summary>
        private static void ValidateIndent(string source, string output) {
            string[] inputLines = source.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
            string[] outputLines = output.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
            if (inputLines.Length != outputLines.Length) Fail();
            for (int i = 0; i < inputLines.Length; i++) {
                if (!string.Equals(inputLines[i].TrimStart(), outputLines[i].TrimStart(), StringComparison.Ordinal)) Fail();
            }
        }

        /// <summary>Checks or normalizes one bounded display-only part of the Markdown response.</summary>
        private static XDocument ParseXml(string text) {
            if (text == null || text.Length > 8 * 1048576) Fail();
            try {
                using (var reader = XmlReader.Create(new StringReader(text), new XmlReaderSettings {
                    DtdProcessing = DtdProcessing.Prohibit,
                    XmlResolver = null,
                    MaxCharactersInDocument = 8 * 1048576,
                    IgnoreWhitespace = false
                })) {
                    var document = XDocument.Load(reader, LoadOptions.PreserveWhitespace);
                    if (document.Root == null || document.Root.DescendantsAndSelf().Take(100001).Count() > 100000 ||
                        document.Root.DescendantsAndSelf().Any(element => element.Ancestors().Take(129).Count() > 128) ||
                        document.Nodes().Any(node => node is XProcessingInstruction || node is XDocumentType)) Fail();
                    return document;
                }
            } catch (Exception exception) when (exception is XmlException || exception is InvalidOperationException) {
                throw new InvalidDataException("Invalid Markdown XML output.");
            }
        }

        /// <summary>Checks or normalizes one bounded display-only part of the Markdown response.</summary>
        private static string Decode(string value) {
            return value.Replace("&lt;", "<").Replace("&gt;", ">").Replace("&#39;", "'")
                .Replace("&nbsp;", " ").Replace("&quot;", "\"").Replace("&amp;", "&").Replace("<br />", "\n");
        }

        /// <summary>Checks or normalizes one bounded display-only part of the Markdown response.</summary>
        internal static string HtmlDecodeOnce(string value) {
            return value.Replace("&lt;", "<").Replace("&gt;", ">").Replace("&#39;", "'")
                .Replace("&nbsp;", " ").Replace("&quot;", "\"").Replace("&amp;", "&");
        }

        /// <summary>Checks or normalizes one bounded display-only part of the Markdown response.</summary>
        private static HashSet<string> Set(params string[] values) => new HashSet<string>(values, StringComparer.Ordinal);

        /// <summary>Checks or normalizes one bounded display-only part of the Markdown response.</summary>
        private static void Fail() {
            throw new InvalidDataException("Invalid Markdown output.");
        }
    }
}
