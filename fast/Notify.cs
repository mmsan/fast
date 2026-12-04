using System;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Controls.Primitives;
using ContextMenu = System.Windows.Controls.ContextMenu;
using MenuItem = System.Windows.Controls.MenuItem;

namespace fast
{
    static class Notify
    {
        private static NotifyIcon notifyIcon;
        private static Window mainWindow;
        private static ContextMenu trayMenu;
        private static bool scriptConfigurationOpening;
        /// <summary>
        /// 托盘
        /// </summary>
        public static void Binding(Window window)
        {
            mainWindow = window;

            //设置托盘的各个属性
            notifyIcon = new NotifyIcon
            {
                Text = "FastGoTo",
                Icon = System.Drawing.Icon.ExtractAssociatedIcon(System.Windows.Forms.Application.ExecutablePath),
                Visible = true
            };
            notifyIcon.MouseClick += new System.Windows.Forms.MouseEventHandler(notifyIcon_MouseClick);

            var settings = new MenuItem { Header = I18n.T("Settings") };
            settings.Click += settings_Click;
            var scriptConfiguration = new MenuItem { Header = I18n.T("Script configuration") };
            scriptConfiguration.Click += scriptConfiguration_Click;
            var subscription = new MenuItem { Header = I18n.T("Subscription") };
            subscription.Click += subscription_Click;
            var exit = new MenuItem { Header = I18n.T("Exit program") };
            exit.Click += exit_Click;
            trayMenu = new ContextMenu {
                Style = (Style)System.Windows.Application.Current.FindResource("PopupContextMenuStyle"),
                Placement = PlacementMode.MousePoint
            };
            trayMenu.Resources[typeof(MenuItem)] = System.Windows.Application.Current.FindResource("PopupContextMenuItemStyle");
            trayMenu.Items.Add(settings);
            trayMenu.Items.Add(scriptConfiguration);
            trayMenu.Items.Add(subscription);
            trayMenu.Items.Add(exit);

            //窗体状态改变时候触发
            mainWindow.StateChanged += new EventHandler(SysTray_StateChanged);
        }

        /// <summary>Opens or activates the single settings window from the tray menu.</summary>
        private static void settings_Click(object sender, EventArgs e) {
            OpenSettings();
        }

        /// <summary>Queues the normal single-instance settings UI for tray and fixed window-message requests.</summary>
        internal static void OpenSettings() {
            App.Current.Dispatcher.BeginInvoke(new Action(() => {
                var window = (Window)fast.loader.Tool.CreateInstance(typeof(fast.tools.EditSetting), out var existing);
                if (existing) return;
                App.SetIco(window);
                window.Show();
            }));
        }

        /// <summary>Uses the existing runtime launch flow and coalesces repeated tray clicks while opening.</summary>
        private static void scriptConfiguration_Click(object sender, EventArgs e)
        {
            mainWindow.Dispatcher.BeginInvoke(new Action(async () => {
                if (scriptConfigurationOpening) return;
                scriptConfigurationOpening = true;
                try {
                    var opened = await System.Threading.Tasks.Task.Run(() => ScriptConfigurationService.Open(null));
                    if (!opened) Log.Error(I18n.T("Configuration runtime is unavailable. Reconnect Node and retry."), isShow: true);
                } finally {
                    scriptConfigurationOpening = false;
                }
            }));
        }

        /// <summary>Opens the account window in subscription mode with its available sign-in choices.</summary>
        private static void subscription_Click(object sender, EventArgs e) {
            OpenSubscription();
        }

        /// <summary>Shares the existing subscription window between the tray and startup navigation.</summary>
        internal static void OpenSubscription() {
            App.Current.Dispatcher.BeginInvoke(new Action(() => {
                var window = (fast.tools.LoginWindow)fast.loader.Tool.CreateInstance(typeof(fast.tools.LoginWindow), out var existing);
                window.ShowSubscription();
                if (existing) return;
                App.SetIco(window);
                window.Show();
            }));
        }

        /// <summary>Reports account completion when the foreground is unavailable and the target has no taskbar button.</summary>
        internal static void ShowAccountReturnNotice(string message) {
            notifyIcon?.ShowBalloonTip(5000, "FastGoTo", message, ToolTipIcon.Info);
        }

        /// <summary>
        /// 隐藏并释放托盘图标。
        /// </summary>
        public static void DisposeTrayIcon()
        {
            if (notifyIcon == null) return;

            if (mainWindow != null) mainWindow.StateChanged -= SysTray_StateChanged;
            notifyIcon.MouseClick -= notifyIcon_MouseClick;
            notifyIcon.Visible = false;
            if (trayMenu != null) trayMenu.IsOpen = false;
            trayMenu = null;
            notifyIcon.Dispose();
            notifyIcon = null;
            mainWindow = null;
        }

        /// <summary>
        /// 鼠标单击
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="e"></param>
        private static void notifyIcon_MouseClick(object sender, System.Windows.Forms.MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Right) {
                mainWindow.Dispatcher.BeginInvoke(new Action(() => {
                    if (trayMenu == null) return;
                    ((MenuItem)trayMenu.Items[0]).Header = I18n.T("Settings");
                    ((MenuItem)trayMenu.Items[1]).Header = I18n.T("Script configuration");
                    ((MenuItem)trayMenu.Items[2]).Header = I18n.T("Subscription");
                    ((MenuItem)trayMenu.Items[3]).Header = I18n.T("Exit program");
                    trayMenu.IsOpen = true;
                }));
                return;
            }
            //如果鼠标左键单击
            if (e.Button == MouseButtons.Left)
            {
                if (mainWindow.Visibility == Visibility.Visible)
                {
                    mainWindow.Visibility = Visibility.Hidden;
                }
                else
                {
                    mainWindow.Visibility = Visibility.Visible;
                    mainWindow.Activate();
                }
            }
        }

        /// <summary>
        /// 窗体状态改变时候触发
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="e"></param>
        private static void SysTray_StateChanged(object sender, EventArgs e)
        {
            if (mainWindow.WindowState == WindowState.Minimized)
            {
                mainWindow.Visibility = Visibility.Hidden;
            }
        }

        /// <summary>
        /// 退出选项
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="e"></param>
        private static void exit_Click(object sender, EventArgs e)
        {
            App.ExitProgram();
        }

    }
}
