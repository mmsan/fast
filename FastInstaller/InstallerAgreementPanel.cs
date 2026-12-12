using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using static FastInstaller.InstallerText;
using static FastInstaller.SetupWindow;

namespace FastInstaller
{
    /// <summary>Collects explicit consent for the two complete documents embedded in the signed release.</summary>
    internal sealed class InstallerAgreementPanel : Grid
    {
        private readonly Action refreshLanguage;
        private readonly TaskCompletionSource<(string Region, string Locale, long AcceptedAtUtc)> confirmation =
            new TaskCompletionSource<(string Region, string Locale, long AcceptedAtUtc)>(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Builds the review page with independently accessible documents and a visible high-risk warning.</summary>
        internal InstallerAgreementPanel(SetupWindow owner, InstallManifest manifest, string suggestedRegion)
        {
            AutomationProperties.SetAutomationId(this, "FastGoTo.SetupAgreement");
            RowDefinitions.Add(new RowDefinition());
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var content = new StackPanel();
            Children.Add(new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
            var title = Text("", 20, FontWeights.SemiBold);
            var introduction = Text("", 14, FontWeights.Normal, 7);
            content.Children.Add(title);
            content.Children.Add(introduction);

            var legal = manifest.Legal;
            ComboBox region = null;
            TextBlock regionPrompt = null;
            if (legal.RequiresRegionChoice)
            {
                regionPrompt = Text("", 14, FontWeights.SemiBold, 10);
                content.Children.Add(regionPrompt);
                region = new ComboBox { Margin = new Thickness(0, 5, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, MinWidth = 164 };
                AutomationProperties.SetAutomationId(region, "FastGoTo.SetupAgreementRegion");
                foreach (var choice in new[] { InstallLegal.China, InstallLegal.Global })
                    region.Items.Add(new ComboBoxItem { Tag = choice });
                if (InstallLegal.IsKnownRegion(suggestedRegion)) region.SelectedIndex = suggestedRegion == InstallLegal.China ? 0 : 1;
                content.Children.Add(region);
            }
            var links = new StackPanel();
            content.Children.Add(links);

            var warning = new StackPanel();
            var warningTitle = Text("", 14, FontWeights.SemiBold);
            var warningText = Text("", 13, FontWeights.Normal, 4);
            warning.Children.Add(warningTitle);
            warning.Children.Add(warningText);
            content.Children.Add(new Border { Child = warning, Background = ColorBrush("#F8EFE9"),
                BorderBrush = ColorBrush("#DABCAB"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6),
                Padding = new Thickness(11, 8, 11, 8), Margin = new Thickness(0, 13, 0, 0) });

            var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
            Grid.SetRow(actions, 1);
            Children.Add(actions);
            var cancel = ModernButton(T("取消"), false);
            cancel.Margin = new Thickness(0, 0, 8, 0);
            cancel.Click += (_, __) => confirmation.TrySetResult(default);
            AutomationProperties.SetAutomationId(cancel, "FastGoTo.SetupCancelAgreement");
            actions.Children.Add(cancel);
            var agree = ModernButton(T("同意并安装"), true);
            agree.Click += (_, __) =>
            {
                var selected = SelectedRegion();
                var locale = owner.UiLocale;
                if (legal.GetDocuments(selected, locale) != null)
                {
                    owner.LockLanguage();
                    confirmation.TrySetResult((selected, locale, DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
                }
            };
            AutomationProperties.SetAutomationId(agree, "FastGoTo.SetupAgreeAndInstall");
            actions.Children.Add(agree);

            Hyperlink terms = null;
            refreshLanguage = () =>
            {
                title.Text = T("安装前请阅读");
                introduction.Text = T("安装 FastGoTo {0} 前，请阅读并同意以下协议。", manifest.Version);
                warningTitle.Text = T("重要提醒");
                warningText.Text = T("自动识别可能出错。交易、付款等高风险操作，请自行核对并手动完成，不要交给脚本自动执行。");
                cancel.Content = T("取消");
                agree.Content = T("同意并安装");
                if (region != null)
                {
                    var prompt = InstallLegal.RegionPrompt(owner.UiLocale);
                    regionPrompt.Text = prompt;
                    AutomationProperties.SetName(region, prompt);
                    foreach (ComboBoxItem choice in region.Items)
                    {
                        var identifier = (string)choice.Tag;
                        var name = InstallLegal.RegionLabel(identifier, owner.UiLocale);
                        choice.Content = identifier == suggestedRegion ? T("{0}（建议）", name) : name;
                    }
                }
                UpdateDocuments();
            };
            RefreshLanguage();
            if (region != null) region.SelectionChanged += (_, __) => UpdateDocuments();

            // A plain Enter or window-close gesture never implies agreement.
            Loaded += (_, __) => Keyboard.Focus((IInputElement)region ?? terms);
            PreviewKeyDown += (_, e) =>
            {
                if (e.Key != Key.Escape) return;
                e.Handled = true;
                confirmation.TrySetResult(default);
            };

            string T(string source, params object[] arguments) => owner.TextForUi(source, arguments);

            string SelectedRegion()
            {
                return legal.DefaultReceiptRegion ?? (region?.SelectedItem as ComboBoxItem)?.Tag as string;
            }

            void UpdateDocuments()
            {
                var documents = legal.GetDocuments(SelectedRegion(), owner.UiLocale);
                links.Children.Clear();
                agree.IsEnabled = documents != null;
                if (documents == null) return;
                terms = AddDocumentLink(links, owner, T("使用协议"), documents.Terms, "FastGoTo.SetupTerms");
                AddDocumentLink(links, owner, T("隐私政策"), documents.Privacy, "FastGoTo.SetupPrivacy");
            }
        }

        internal void RefreshLanguage() => refreshLanguage();

        /// <summary>Waits for a click or closes the review if the setup operation is cancelled.</summary>
        internal async Task<(string Region, string Locale, long AcceptedAtUtc)> WaitAsync(CancellationToken cancellation)
        {
            using (cancellation.Register(() => confirmation.TrySetCanceled())) return await confirmation.Task;
        }

        /// <summary>Opens the exact signed text locally, without navigating to mutable web content.</summary>
        private static Hyperlink AddDocumentLink(Panel content, SetupWindow owner, string name, InstallLegalDocument document, string id)
        {
            var label = name + " (" + document.Version + ")";
            var link = new Hyperlink(new Run(label)) { Foreground = ColorBrush("#175597"), Focusable = true };
            AutomationProperties.SetAutomationId(link, id);
            link.Click += (_, __) => ShowDocument(owner, label, document.Text);
            var line = Text("", 14, FontWeights.Normal, 7);
            line.Inlines.Add(link);
            content.Children.Add(line);
            return link;
        }

        /// <summary>Displays the full versioned document as scrollable, selectable plain text.</summary>
        private static void ShowDocument(SetupWindow owner, string title, string text)
        {
            var reader = new Window { Owner = owner, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Title = title, Icon = owner.Icon, FontFamily = owner.FontFamily, Language = owner.Language,
                Width = Math.Min(660, SystemParameters.WorkArea.Width), Height = Math.Min(610, SystemParameters.WorkArea.Height) };
            var layout = new DockPanel { Margin = new Thickness(18) };
            var close = ModernButton(owner.TextForUi("关闭"), false);
            close.IsCancel = true;
            close.HorizontalAlignment = HorizontalAlignment.Right;
            close.Margin = new Thickness(0, 12, 0, 0);
            close.Click += (_, __) => reader.Close();
            DockPanel.SetDock(close, Dock.Bottom);
            layout.Children.Add(close);
            var document = new TextBox { Text = text, IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                FontSize = 14, Padding = new Thickness(10), VerticalContentAlignment = VerticalAlignment.Top };
            AutomationProperties.SetName(document, title);
            layout.Children.Add(document);
            reader.Content = layout;
            reader.ShowDialog();
        }

        /// <summary>Creates consistently wrapped text for the review page.</summary>
        private static TextBlock Text(string value, double size, FontWeight weight, double top = 0)
        {
            return new TextBlock { Text = value, FontSize = size, FontWeight = weight,
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, top, 0, 0) };
        }
    }
}
