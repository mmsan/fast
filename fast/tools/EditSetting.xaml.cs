using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using fast.cmds;
using fast.controls;
using fast.utils;
using Microsoft.Win32;
using Newtonsoft.Json.Linq;

namespace fast.tools {
  /// <summary>Edits validated settings and applies each completed change automatically.</summary>
  [Tool(Name = "Settings", IsUseForTopWindow = false)]
  public partial class EditSetting : Window {
    private SettingsModel draft;
    private readonly List<Action> readers = new List<Action>();
    private readonly Dictionary<string, (FieldShell Field, int Section)> fields = new Dictionary<string, (FieldShell, int)>();
    private readonly HashSet<FrameworkElement> searchableFields = new HashSet<FrameworkElement>();
    private readonly List<StackPanel> pages = new List<StackPanel>();
    private readonly List<Button> navigation = new List<Button>();
    private readonly List<string> sectionNames = new List<string>();
    private TextBlock appearanceColorHeading;
    private CheckBox[] keyboardChoices;
    private CheckBox keyboardSelectAll;
    private TextBox keyboardStatus;
    private StackPanel keyboardPage;
    private bool keyboardUpdating;
    private bool keyboardBusy;
    private byte[] keyboardRegistryAtOpen;
    private bool keyboardRegistryCaptured;
    private bool keyboardRestartPending;
    private int selectedSection;
    private int buildingSection;
    private bool saving;
    private bool dirty;
    private bool allowSettingsRecovery;
    private bool saveQueued;
    private bool closed;
    private static long localeSaveSequence;
    private long queuedSaveStartedAt;
    private Point? headerDragStart;

    /// <summary>Creates the protected single-instance editor on the original target monitor.</summary>
    public EditSetting() {
      var targetHwnd = App.LastWindowHwnd != IntPtr.Zero ? App.LastWindowHwnd : WindowApi.GetForegroundWindow();
      var screen = System.Windows.Forms.Screen.FromHandle(targetHwnd);
      InitializeComponent();
      var clearSearchGlyph = FormActions.IconGlyph(IconFont.clear);
      ClearSettingsSearchButton.Content = clearSearchGlyph;
      FormActions.FadeIconOnHover(ClearSettingsSearchButton, clearSearchGlyph);
      var header = (DockPanel)FindName("Header");
      header.PreviewMouseMove += Header_MouseMove;
      header.PreviewMouseLeftButtonUp += Header_MouseLeftButtonUp;
      header.LostMouseCapture += (_, __) => headerDragStart = null;
      TitleActions.CloseRequested += (_, __) => { if (!saving) Close(); };
      Settings.LocalizedCommandsRefreshed += OnLocalizedCommandsRefreshed;
      draft = SettingsService.CreateDraft();
      BuildForm();
      AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler((_, e) => {
        if (IsLoaded && !saving && e.OriginalSource is DependencyObject source && Sections.IsAncestorOf(source) &&
            (keyboardPage == null || !keyboardPage.IsAncestorOf(source))) dirty = true;
      }));
      AddHandler(UIElement.LostKeyboardFocusEvent, new KeyboardFocusChangedEventHandler((_, e) => {
        if (e.OriginalSource is TextBox box && Sections.IsAncestorOf(box)) AutoSave();
      }));
      AddHandler(ToggleButton.CheckedEvent, new RoutedEventHandler((_, __) => QueueAutoSave()));
      AddHandler(ToggleButton.UncheckedEvent, new RoutedEventHandler((_, __) => QueueAutoSave()));
      AddHandler(Selector.SelectionChangedEvent, new SelectionChangedEventHandler((_, e) => {
        if (e.OriginalSource is ComboBox) QueueAutoSave();
      }));
      Closing += SettingsClosing;
      StateChanged += (_, __) => UpdateMaximizeButton();
      Closed += (_, __) => {
        closed = true;
        Settings.LocalizedCommandsRefreshed -= OnLocalizedCommandsRefreshed;
        ThemeManager.Apply(Settings.Theme);
      };
      Status.Text = SettingsService.StartupMessage ?? "";
      Loaded += (_, __) => {
        try {
          var size = ConfigurationBrowserLauncher.SettingsWindowSize(targetHwnd);
          MinWidth = Math.Min(MinWidth, size.Width);
          MinHeight = Math.Min(MinHeight, size.Height);
          Width = size.Width;
          Height = size.Height;
        } catch (Exception error) {
          Log.ErrorOnlyLog("Settings geometry unavailable: " + error.GetType().Name);
        }
        F.toMidOfScreen(this, screen);
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => {
          Opacity = 1;
          F.bringToFrontOnce(this);
        }));
      };
    }


    /// <summary>Constructs explicit fields for the actual configuration model.</summary>
    private void BuildForm() {
      readers.Clear(); fields.Clear(); pages.Clear(); navigation.Clear(); sectionNames.Clear();
      searchableFields.Clear();
      Sections.Children.Clear(); Navigation.Children.Clear();
      Title = I18n.T("Settings");
      TitleActions.Locale = I18n.NormalizeLocale(draft.Locale);
      UpdateMaximizeButton();
      RestartButton.Content = I18n.T("Restart");
      RestoreSectionButton.Content = I18n.T("Reset page");
      RestoreAllButton.Content = I18n.T("Reset all");
      ExportSettingsButton.Content = I18n.T("Export settings");
      ImportSettingsButton.Content = I18n.T("Import settings");
      MasterPasswordButton.Content = I18n.T("Master password");
      MasterPasswordButton.ToolTip = I18n.T("Manage master password");
      ReconfigureButton.Content = I18n.T("Use these settings after recovery failure");
      RecoveryBanner.Visibility = SettingsService.RecoveryRequired ? Visibility.Visible : Visibility.Collapsed;
      MasterPasswordButton.IsEnabled = !SettingsService.RecoveryRequired;
      ReconfigureButton.Visibility = SettingsService.RecoveryRequired ? Visibility.Visible : Visibility.Collapsed;
      RecoveryHelp.Text = I18n.T("Saved settings cannot be read. Automatic saving is paused. Import a settings file, or explicitly use the settings below. Original protected records will be retained.");
      SettingsSearchHint.Text = I18n.T("Search settings...");
      System.Windows.Automation.AutomationProperties.SetName(SettingsSearch, SettingsSearchHint.Text);
      ClearSettingsSearchButton.ToolTip = I18n.T("Clear search");
      SettingsSearchEmpty.Text = I18n.T("No matching settings");
      Page(I18n.T("General"));
      Choice("Locale", I18n.T("Language"), draft.Locale, new[] { "" }.Concat(I18n.SupportedLocales).ToArray(), value => draft.Locale = value,
        I18n.T("Select Follow system to use the current Windows display language."));
      Check("IsAutoRun", I18n.T("Start with Windows"), draft.IsAutoRun, value => draft.IsAutoRun = value);
      Check("EnableRest", I18n.T("Take a break"), draft.EnableRest, value => draft.EnableRest = value,
        I18n.T("After about 50 minutes of continuous use, a 10-minute break begins. During the break, this option stays on. You can turn it off once the break ends."),
        () => {
          if (!TaskThread.IsResting) return true;
          ToastNotification.Show(this, I18n.T("A break is in progress. You can turn this feature off after the break ends."));
          return false;
        });
      Check("AutoHideTaskbar", I18n.T("Control taskbar visibility"), draft.AutoHideTaskbar,
        value => draft.AutoHideTaskbar = value, I18n.TLong(new Dictionary<string, string> {
          { "ko", "Windows가 작업 표시줄을 자동으로 숨깁니다. 기본 창이 열려 있으면 포인터를 화면 가장자리로 옮겨 표시할 수 있습니다. 창이 숨겨지면 가장자리에서도 표시되지 않습니다. 옵션을 끄면 항상 표시됩니다." },
          { "en", "Windows auto-hides the taskbar. While the main window is open, move the pointer to the screen edge to reveal it. With the window hidden, the taskbar stays hidden at the edge. Turn off this option to keep the taskbar visible." },
          { "zh-CN", "勾选后，Windows 会自动隐藏任务栏。主窗口打开时，把鼠标移到屏幕底边仍可呼出任务栏。主窗口收起后，移到屏幕底边也不会显示。取消勾选后，任务栏恢复常显。" },
          { "zh-TW", "勾選後，Windows 會自動隱藏工作列。主視窗開啟時，把滑鼠移到螢幕底邊仍可叫出工作列。主視窗收起後，移到螢幕底邊也不會顯示。取消勾選後，工作列恢復常駐顯示。" },
          { "es", "Windows oculta automáticamente la barra de tareas. Con la ventana principal abierta, mueve el puntero al borde de la pantalla para mostrarla. Con la ventana oculta, la barra no aparece al llegar al borde. Desactiva la opción para dejarla visible." },
          { "ja", "Windows がタスクバーを自動的に隠します。メインウィンドウの表示中は、ポインターを画面の端に移すと表示できます。ウィンドウを隠すと、端に移しても表示されません。設定をオフにすると常に表示されます。" },
          { "de", "Windows blendet die Taskleiste automatisch aus. Bei geöffnetem Hauptfenster lässt sie sich am Bildschirmrand einblenden. Bei ausgeblendetem Fenster bleibt sie auch dort verborgen. Ist die Option aus, bleibt die Taskleiste sichtbar." },
          { "fr", "Windows masque automatiquement la barre des tâches. Quand la fenêtre principale est ouverte, amenez le pointeur au bord de l’écran pour l’afficher. Quand la fenêtre est masquée, la barre reste cachée au bord. Désactivez l’option pour la laisser visible." }
        }));
      Check("IsQuiet", I18n.T("Quiet mode"), draft.IsQuiet, value => draft.IsQuiet = value);
      Check("EnableCtrlSpace", I18n.T("Enable Ctrl+Space"), draft.EnableCtrlSpace, value => draft.EnableCtrlSpace = value,
        I18n.TLong(new Dictionary<string, string> {
          { "ko", "전역 단축키 Ctrl+Space로 현재 창의 입력 언어를 영어와 FastGoTo UI 언어 간에 전환합니다. UI 언어를 지정하지 않으면 Windows 표시 언어를 사용합니다. 중국어와 일본어는 입력기의 자국어/영숫자 모드를 우선 사용하며, 그다음 설치된 키보드 레이아웃을 사용합니다. 필요한 레이아웃을 설치하세요. UI 언어가 영어이면 다른 언어를 선택하지 않습니다. 다른 앱에서 이 단축키를 사용 중이면 등록에 실패할 수 있습니다." },
          { "en", "Use the global Ctrl+Space shortcut to switch input in the active window between English and the input method matching the FastGoTo display language. If unset, it uses the Windows display language. For Chinese and Japanese, it tries the IME’s native and alphanumeric modes first, then installed keyboard layouts. Install layouts as needed. An English interface does not select another language. A shortcut already in use may fail to register." },
          { "zh-CN", "按全局快捷键 Ctrl+Space，在当前窗口切换英文输入和 FastGoTo 界面语言对应的输入方式。未设置界面语言时，使用 Windows 显示语言。中文和日文优先切换输入法的本地语言和字母输入模式，其次使用已安装的键盘布局。请按需安装布局。界面为英文时不会选择其他语言。快捷键被占用时可能无法注册。" },
          { "zh-TW", "按全域快捷鍵 Ctrl+Space，在目前視窗切換英文輸入和 FastGoTo 介面語言對應的輸入方式。未設定介面語言時，使用 Windows 顯示語言。中文和日文優先切換輸入法的本地語言和字母輸入模式，其次使用已安裝的鍵盤配置。請視需要安裝配置。介面為英文時不會選擇其他語言。快捷鍵被占用時可能無法註冊。" },
          { "es", "Ctrl+Space alterna globalmente en la ventana activa entre inglés y el idioma de FastGoTo (o el idioma de Windows si no se ha elegido). En chino y japonés prioriza los modos nativo/alfanumérico del método de entrada; después usa las distribuciones instaladas. Instale las necesarias. La interfaz en inglés no elige otro idioma. El registro puede fallar si otra aplicación usa el atajo." },
          { "ja", "Ctrl+Space でアクティブなウィンドウの英語と FastGoTo の表示言語を切り替えます (未設定時は Windows の表示言語)。中国語と日本語では IME の母語/英数字モードを優先し、次にインストール済みの配列を使います。必要な配列はインストールしてください。英語表示では他の言語を選びません。他のアプリが使用中の場合は登録できないことがあります。" },
          { "de", "Ctrl+Space wechselt global im aktiven Fenster zwischen Englisch und der FastGoTo-Oberflächensprache (ohne Auswahl gilt die Windows-Oberflächensprache). Chinesisch und Japanisch nutzen bevorzugt den nativen/alphanumerischen IME-Modus, danach installierte Tastaturlayouts. Benötigte Layouts müssen installiert sein. Bei englischer Oberfläche wird keine andere Sprache gewählt. Ist das Kürzel belegt, kann die Registrierung fehlschlagen." },
          { "fr", "Ctrl+Space bascule globalement la fenêtre active entre l’anglais et la langue de FastGoTo (celle de Windows si aucun choix). Pour le chinois et le japonais, les modes natif/alphanumérique de la méthode de saisie sont prioritaires, puis les dispositions installées. Installez les dispositions nécessaires. Une interface anglaise ne choisit pas une autre langue. L’enregistrement peut échouer si le raccourci est déjà utilisé." }
        }));
      Check("EnableShiftTapShortcuts", I18n.T("Single Shift shortcuts"), draft.EnableShiftTapShortcuts,
        value => draft.EnableShiftTapShortcuts = value, I18n.TLong(new Dictionary<string, string> {
          { "ko", "Shift를 한 번 눌러 브라우저의 버튼·링크를 검색하거나, E/D/S/F로 단어나 줄을 임시 선택(무조작 시 자동 종료)하거나, 선택한 명령을 실행합니다. 기본값은 꺼짐이며 입력기와 충돌할 수 있습니다. 위의 Ctrl+Space를 활성화하면 영어 입력과 FastGoTo의 표시 언어에 해당하는 입력 방식 사이를 전환할 수 있습니다. 충돌이 계속되면 입력기 자체의 Shift 언어 전환을 끄세요." },
          { "en", "Tap Shift to find browser buttons or links, temporarily select words or lines with E/D/S/F (exits after inactivity), or run the selected command. Off by default and may conflict with input methods. Enable Ctrl+Space above to switch between English input and the input method for the FastGoTo display language. If conflicts persist, disable Shift language switching in your input method." },
          { "zh-CN", "单按 Shift 可检索浏览器中的按钮与链接、用 E/D/S/F 临时选词或选行（无操作后自动退出），或执行选中命令。此功能默认关闭，可能与输入法冲突。建议启用上方的 Ctrl+Space，在英文输入和界面语言对应的输入方式之间切换。若仍有冲突，请关闭输入法自带的 Shift 语言切换功能。" },
          { "zh-TW", "單按 Shift 可搜尋瀏覽器中的按鈕與連結、用 E/D/S/F 暫時選取單字或行（無操作後自動退出），或執行選取命令。此功能預設關閉，可能與輸入法衝突。建議啟用上方的 Ctrl+Space，在英文輸入和介面語言對應的輸入方式之間切換。若仍有衝突，請關閉輸入法內建的 Shift 語言切換功能。" },
          { "es", "Pulsa Shift para buscar botones o enlaces del navegador, seleccionar temporalmente palabras o líneas con E/D/S/F (sale tras inactividad) o ejecutar el comando seleccionado. Está desactivado por defecto y puede entrar en conflicto con los métodos de entrada. Activa Ctrl+Space arriba para alternar entre la entrada en inglés y la correspondiente al idioma de la interfaz de FastGoTo. Si el conflicto persiste, desactiva el cambio de idioma con Shift en el método de entrada." },
          { "ja", "Shift を単独で押すと、ブラウザー内のボタンやリンクの検索、E/D/S/F による単語・行の一時選択（無操作で自動終了）、選択中コマンドの実行が行えます。既定ではオフで、入力方式と競合する場合があります。上の Ctrl+Space を有効にすると、英語入力と FastGoTo の表示言語に対応する入力方式を切り替えられます。競合が続く場合は入力方式側の Shift 言語切替をオフにしてください。" },
          { "de", "Shift allein drücken, um Browser-Schaltflächen oder Links zu suchen, Wörter oder Zeilen vorübergehend mit E/D/S/F auszuwählen (endet bei Inaktivität) oder den gewählten Befehl auszuführen. Standardmäßig deaktiviert. Kann mit Eingabemethoden kollidieren. Aktiviere oben Ctrl+Space, um zwischen der englischen Eingabe und der Eingabemethode für die FastGoTo-Anzeigesprache zu wechseln. Wenn der Konflikt bestehen bleibt, deaktiviere den Shift-Sprachwechsel der Eingabemethode." },
          { "fr", "Appuyez sur Shift seul pour rechercher des boutons ou liens du navigateur, sélectionner temporairement des mots ou lignes avec E/D/S/F (fin après inactivité) ou exécuter la commande sélectionnée. Désactivé par défaut, il peut entrer en conflit avec les méthodes de saisie. Activez Ctrl+Space ci-dessus pour basculer entre la saisie en anglais et celle correspondant à la langue de l’interface de FastGoTo. Si le conflit persiste, désactivez le changement de langue par Shift dans la méthode de saisie." }
        }));
      Check("EnableShiftF13Shortcuts", I18n.T("Shift+F24 continuous selection"), draft.EnableShiftF13Shortcuts,
        value => draft.EnableShiftF13Shortcuts = value, I18n.TLong(new Dictionary<string, string> {
          { "ko", "Shift+F24를 눌러 단어 및 줄 연속 선택 모드로 전환한 다음 E/D/S/F를 사용하세요. 기본적으로 켜져 있습니다. 이 옵션을 끄면 현재 연속 선택 모드가 종료됩니다." },
          { "en", "Press Shift+F24 to enter continuous word or line selection, then use E/D/S/F. This option is on by default. Turning it off ends the current mode." },
          { "zh-CN", "按 Shift+F24 进入持续选词或选行模式，再用 E/D/S/F 操作。此功能默认开启。关闭开关会退出当前模式。" },
          { "zh-TW", "按 Shift+F24 進入持續選取單字或行的模式，再用 E/D/S/F 操作。此功能預設開啟。關閉開關會退出目前模式。" },
          { "es", "Pulse Shift+F24 para activar la selección continua de palabras y líneas y use E/D/S/F. Activado por defecto. Desactivar esta opción termina el modo continuo actual." },
          { "ja", "Shift+F24 で単語や行の継続選択モードに入り、E/D/S/F で操作します。既定ではオンです。オフにすると現在の継続モードを終了します。" },
          { "de", "Shift+F24 aktiviert die fortlaufende Wort- und Zeilenauswahl mit E/D/S/F. Standardmäßig aktiviert. Ausschalten beendet den aktuellen fortlaufenden Modus." },
          { "fr", "Appuyez sur Shift+F24 pour activer la sélection continue de mots et de lignes avec E/D/S/F. Activé par défaut. Désactiver cette option termine le mode continu actuel." }
        }));
      Check("EnableFJShortcuts", I18n.T("Hold F/J for shortcuts"), draft.EnableFJShortcuts,
        value => draft.EnableFJShortcuts = value, I18n.TLong(new Dictionary<string, string> {
          { "ko", "F를 누른 상태에서 I/J/K/L 등의 키를 눌러 커서를 이동합니다. J를 누른 상태에서 E/D/S/F를 눌러 단어나 줄을 선택합니다. 기본적으로 켜져 있습니다. F/J를 일반 문자로 입력하려면 이 옵션을 끄세요." },
          { "en", "Hold F and use keys such as I/J/K/L to move the cursor. Hold J and use E/D/S/F to select words or lines. This option is on by default. Turn it off to type F and J normally." },
          { "zh-CN", "按住 F，配合 I/J/K/L 等键移动光标。按住 J，配合 E/D/S/F 选词或选行。此功能默认开启。关闭后，F/J 恢复为普通字母输入。" },
          { "zh-TW", "按住 F，搭配 I/J/K/L 等鍵移動游標。按住 J，搭配 E/D/S/F 選取單字或行。此功能預設開啟。關閉後，F/J 恢復為一般字母輸入。" },
          { "es", "Mantenga F y pulse I/J/K/L, etc. para mover el cursor. Mantenga J y pulse E/D/S/F para seleccionar palabras o líneas. Activado por defecto. Desactívelo para escribir F/J normalmente." },
          { "ja", "F を押したまま I/J/K/L などを押すとカーソルを移動できます。J を押したまま E/D/S/F を押すと単語や行を選択できます。既定でオンです。オフにすると F/J は通常の文字入力になります。" },
          { "de", "F gedrückt halten und I/J/K/L usw. drücken, um den Cursor zu bewegen. J gedrückt halten und E/D/S/F drücken, um Wörter oder Zeilen auszuwählen. Standardmäßig aktiviert. Zum normalen Eingeben von F/J ausschalten." },
          { "fr", "Maintenez F et appuyez sur I/J/K/L, etc. pour déplacer le curseur. Maintenez J et appuyez sur E/D/S/F pour sélectionner des mots ou des lignes. Activé par défaut. Désactivez pour saisir F/J normalement." }
        }));

      List("WithoutBackupPointProcess", I18n.T("Programs that do not restore the mouse position"), draft.WithoutBackupPointProcess, value => draft.WithoutBackupPointProcess = value, help:
        I18n.T("When a listed program is in the foreground, the pointer does not return to its original position after mouse automation."));
      fields["WithoutBackupPointProcess"].Field.Margin = new Thickness(0, 0, 0, 25);

      Page(I18n.T("Appearance"));
      ThemeChoice();
      var fontOrderHelp = I18n.TLong(new Dictionary<string, string> {
        { "ko", "글꼴은 왼쪽부터 순서대로 사용합니다. 비워 두면 Consolas를 기본으로 사용합니다. 표시할 수 없는 문자는 UI 언어에 맞는 Noto 글꼴이 있으면 해당 글꼴로 표시합니다." },
        { "en", "Fonts are tried from left to right. Leave the list empty to use Consolas by default. When a character is missing, an available Noto font matching the interface language helps display it." },
        { "zh-CN", "按从左到右的顺序优先使用字体。留空时默认使用 Consolas。遇到缺失字符时，若有适用的 Noto 字体，会按界面语言补充。" },
        { "zh-TW", "按從左到右的順序優先使用字型。留空時預設使用 Consolas。遇到缺少的字元時，若有適用的 Noto 字型，會依介面語言補充。" },
        { "es", "Las fuentes se prueban de izquierda a derecha. Deja la lista vacía para usar Consolas de forma predeterminada. Si falta un carácter, se usa una fuente Noto del idioma de la interfaz cuando está disponible." },
        { "ja", "フォントは左から順に使います。空欄の場合は Consolas が既定です。表示できない文字には、利用可能であれば表示言語に合った Noto フォントを使います。" },
        { "de", "Die Schriften werden von links nach rechts verwendet. Ist die Liste leer, gilt Consolas als Standard. Für fehlende Zeichen wird eine verfügbare Noto-Schrift passend zur Anzeigesprache verwendet." },
        { "fr", "Les polices sont essayées de gauche à droite. Laissez la liste vide pour utiliser Consolas par défaut. Si un caractère manque, une police Noto correspondant à la langue de l’interface est utilisée lorsqu’elle est disponible." }
      });
      FontChain("Font", I18n.T("UI font stack"), draft.Font, value => draft.Font = value, fontOrderHelp);
      FontChain("CodeFont", I18n.T("Code font stack"), draft.CodeFont, value => draft.CodeFont = value, fontOrderHelp);
      AppearanceColors();
      Page(I18n.T("Applications and folders"));
      Path("Project.Nodejs", "Node.js", draft.Project.Nodejs, value => draft.Project.Nodejs = value, true, I18n.T("Script project root. Leave empty to use the fastjs folder in the application directory."));
      Path("Project.Python", "Python", draft.Project.Python, value => draft.Project.Python = value, true, I18n.T("Script project root. Leave empty to use the fastpy folder in the application directory."));
      Path("Project.Note", I18n.T("Notes"), draft.Project.Note, value => draft.Project.Note = value, true,
        I18n.T("Local notes folder. Leave empty to use the fast-notes folder in the application directory."));
      Path("Project.Bat", I18n.T("Batch commands"), draft.Project.Bat, value => draft.Project.Bat = value, true,
        I18n.T("Batch command folder. Leave empty to use the built-in bat folder."));
      Path("EditerPath", I18n.T("Default code editor"), draft.EditerPath, value => draft.EditerPath = value, false,
        I18n.T("FastGoTo tries this editor first when opening files. If it is unset or unavailable, FastGoTo uses VSCode."));

      Page(I18n.T("Search and matching"));
      List("Search.Path", I18n.T("Search directories"), draft.Search.Path, value => draft.Search.Path = value, true,
        I18n.T("Search the listed folders, including subfolders."));
      List("Search.PathRoot", I18n.T("Search root directories"), draft.Search.PathRoot, value => draft.Search.PathRoot = value, true,
        I18n.T("Search only the top level of the listed folders, without scanning inside subfolders."));
      BuildSynonyms();
      BuildRegex();

      Page(I18n.T("Automatic window closing"));
      List("AutoCloseWindow.Title", I18n.T("Window titles"), draft.AutoCloseWindow.Title, value => draft.AutoCloseWindow.Title = value, help:
        I18n.T("Close windows whose full title matches a listed title when they come to the foreground."));
      List("AutoCloseWindow.ClassName", I18n.T("Window class names"), draft.AutoCloseWindow.ClassName, value => draft.AutoCloseWindow.ClassName = value, help:
        I18n.T("Close windows whose class name matches a listed name when they come to the foreground."));
      List("AutoCloseWindow.ProcessName", I18n.T("Window process names"), draft.AutoCloseWindow.ProcessName, value => draft.AutoCloseWindow.ProcessName = value, help:
        I18n.T("During periodic checks, close windows belonging to the listed processes. The .exe suffix is optional."));
      var closeAfterIdle = I18n.T("Close matching windows after more than 5 minutes away from the foreground.");
      List("AutoCloseWindowLater", I18n.T("Close windows later"), draft.AutoCloseWindowLater, value => draft.AutoCloseWindowLater = value, help: closeAfterIdle);
      List("AutoCloseProcess", I18n.T("Close processes after a delay"), draft.AutoCloseProcess, value => draft.AutoCloseProcess = value, help: closeAfterIdle);
      List("AutoCloseProcessLostFocus", I18n.T("Close processes on focus loss"), draft.AutoCloseProcessLostFocus, value => draft.AutoCloseProcessLostFocus = value, help:
        I18n.T("During periodic checks, close windows of the listed processes that are no longer in the foreground."));
      BuildKeyboardMappings();
      foreach (var page in pages)
        foreach (var field in page.Children.OfType<FieldShell>())
          field.Margin = new Thickness(0, 0, 0, 25);
      ThemeManager.Apply(draft.Theme);
      SelectSection(Math.Min(selectedSection, pages.Count - 1));
    }

    /// <summary>Adds a named navigation destination.</summary>
    private void Page(string name) {
      buildingSection = pages.Count;
      var page = new StackPanel(); pages.Add(page); Sections.Children.Add(page); sectionNames.Add(name);
      var button = new Button { MinHeight = 38, HorizontalContentAlignment = HorizontalAlignment.Left };
      button.Content = new TextBlock { Text = name, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(18, 7, 12, 7) };
      var index = buildingSection; button.Click += (_, __) => { SettingsSearch.Clear(); SelectSection(index); };
      navigation.Add(button); Navigation.Children.Add(button);
    }

    /// <summary>Shows one page without replacing its active controls.</summary>
    private void SelectSection(int index) {
      selectedSection = index;
      ApplySettingsFilter();
      FormScroll.ScrollToTop();
    }

    /// <summary>Filters existing controls across every page without changing their values.</summary>
    private void ApplySettingsFilter() {
      var query = SettingsSearch.Text.Trim();
      var searching = query.Length != 0;
      foreach (var page in pages)
        foreach (FrameworkElement child in page.Children) child.Visibility = Visibility.Visible;
      foreach (var field in searchableFields) field.Visibility = Visibility.Visible;
      UpdateAppearanceColors();
      if (searching)
        foreach (var field in searchableFields)
          if (field.Visibility == Visibility.Visible && !MatchesSettingsSearch(field, query)) field.Visibility = Visibility.Collapsed;
      var matches = searchableFields.Where(field => field.Visibility == Visibility.Visible).ToList();
      for (var i = 0; i < pages.Count; i++) {
        var hasMatches = false;
        if (searching) {
          foreach (FrameworkElement child in pages[i].Children) {
            var visible = matches.Any(field => child == field || child.IsAncestorOf(field));
            if (child == appearanceColorHeading)
              visible = fields.Any(field => (field.Key.StartsWith("DarkColors.", StringComparison.Ordinal) ||
                field.Key.StartsWith("LightColors.", StringComparison.Ordinal)) && field.Value.Field.Visibility == Visibility.Visible);
            child.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            hasMatches |= visible;
          }
        }
        pages[i].Visibility = (searching ? hasMatches : i == selectedSection) ? Visibility.Visible : Visibility.Collapsed;
        navigation[i].SetResourceReference(StyleProperty, !searching && i == selectedSection
          ? "SettingsNavigationSelectedButtonStyle" : "SettingsNavigationButtonStyle");
      }
      SettingsSearchHint.Visibility = SettingsSearch.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
      ClearSettingsSearchButton.Visibility = SettingsSearch.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
      SettingsSearchEmpty.Visibility = searching && matches.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
      RestoreSectionButton.IsEnabled = !searching && !keyboardBusy;
    }

    /// <summary>Matches localized labels, descriptions and displayed values as literal text.</summary>
    private static bool MatchesSettingsSearch(DependencyObject element, string query) {
      if (element is Popup) return false;
      string text = null;
      if (element is RichTextBox rich) text = new TextRange(rich.Document.ContentStart, rich.Document.ContentEnd).Text;
      else if (element is TextBox input) text = input.Text;
      else if (element is TextBlock label) text = label.Text;
      else if (element is FontChainPicker fonts) {
        if (fonts.Value.IndexOf(query, StringComparison.CurrentCultureIgnoreCase) >= 0) return true;
      }
      else if (element is ComboBox choice)
        text = choice.SelectedItem is KeyValuePair<string, string> selected ? selected.Value : choice.Text;
      else if (element is ContentControl content && content.Content is string caption) text = caption;
      if (text != null) return text.IndexOf(query, StringComparison.CurrentCultureIgnoreCase) >= 0;
      return LogicalTreeHelper.GetChildren(element).OfType<DependencyObject>().Any(child => MatchesSettingsSearch(child, query));
    }

    /// <summary>Updates the global results while preserving focus in the search input.</summary>
    private void SettingsSearch_TextChanged(object sender, TextChangedEventArgs e) {
      if (SettingsSearchEmpty == null || pages.Count == 0) return;
      ApplySettingsFilter();
      FormScroll.ScrollToTop();
    }

    /// <summary>Restores ordinary section navigation after a search.</summary>
    private void ClearSettingsSearch_Click(object sender, RoutedEventArgs e) {
      SettingsSearch.Clear();
    }

    /// <summary>Adds explicit machine keyboard toggles without exporting machine-specific backups.</summary>
    private void BuildKeyboardMappings() {
      Page(I18n.T("Keyboard mapping"));
      var page = pages[buildingSection];
      keyboardPage = page;
      var help = FieldShell.SelectableText(I18n.T("Keyboard mapping help"));
      help.SetResourceReference(TextBox.ForegroundProperty, "HelpTextBrush");
      help.SetResourceReference(TextBox.FontSizeProperty, "UiFontSizeSmall");
      keyboardSelectAll = new CheckBox { VerticalAlignment = VerticalAlignment.Center };
      keyboardSelectAll.SetResourceReference(StyleProperty, "AppCheckBoxStyle");
      var allRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(15, 0, 0, 4) };
      allRow.Children.Add(keyboardSelectAll);
      allRow.Children.Add(FieldShell.SelectableText(I18n.T("Select all keyboard mappings")));
      page.Children.Add(allRow);
      searchableFields.Add(allRow);
      var labels = new[] { I18n.T("Caps Lock → F24"), I18n.T("Right Alt → F23"), I18n.T("Right Ctrl → F22"),
        I18n.T("Menu key → F20"), I18n.T("Right Windows → F19") };
      var choices = new StackPanel();
      keyboardChoices = new CheckBox[labels.Length];
      for (var index = 0; index < labels.Length; index++) {
        var input = new CheckBox { VerticalAlignment = VerticalAlignment.Center };
        input.SetResourceReference(StyleProperty, "AppCheckBoxStyle");
        System.Windows.Automation.AutomationProperties.SetName(input, labels[index]);
        var row = new Grid { Margin = new Thickness(0, 0, 0, index < labels.Length - 1 ? 25 : 0) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.Children.Add(input);
        var keys = labels[index].Split('→');
        var mapping = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        mapping.Children.Add(FormActions.KeyTag(keys[0].Trim()));
        mapping.Children.Add(FieldShell.SelectableText(" → "));
        mapping.Children.Add(FormActions.KeyTag(keys[1].Trim()));
        Grid.SetColumn(mapping, 1);
        row.Children.Add(mapping);
        var purpose = FieldShell.SelectableText(index == 0 ? I18n.T("Used for one-click processing")
          : I18n.T("Extends custom hotkey combinations"));
        purpose.Margin = new Thickness(12, 0, 0, 0);
        purpose.VerticalAlignment = VerticalAlignment.Center;
        purpose.SetResourceReference(TextBox.FontSizeProperty, "UiFontSizeSmall");
        purpose.SetResourceReference(TextBox.ForegroundProperty, "HelpTextBrush");
        Grid.SetColumn(purpose, 2);
        row.Children.Add(purpose);
        choices.Children.Add(row);
        searchableFields.Add(row);
        keyboardChoices[index] = input;
        input.Checked += KeyboardMappingChanged;
        input.Unchecked += KeyboardMappingChanged;
      }
      var group = new Border { Padding = new Thickness(10), Margin = new Thickness(0, 6, 6, 6), Child = choices };
      page.Children.Add(new FieldShell("", group));
      var helpField = new FieldShell("", help);
      page.Children.Add(helpField);
      searchableFields.Add(helpField);
      System.Windows.Automation.AutomationProperties.SetName(keyboardSelectAll, I18n.T("Select all keyboard mappings"));
      keyboardSelectAll.Checked += KeyboardSelectAllChanged;
      keyboardSelectAll.Unchecked += KeyboardSelectAllChanged;
      keyboardSelectAll.Indeterminate += KeyboardSelectAllChanged;
      keyboardStatus = FieldShell.SelectableText("");
      keyboardStatus.SetResourceReference(TextBox.FontSizeProperty, "UiFontSizeSmall");
      page.Children.Add(keyboardStatus);
      try {
        if (!keyboardRegistryCaptured) {
          keyboardRegistryAtOpen = KeyboardScancodeMap.Read();
          keyboardRegistryCaptured = true;
        }
        RefreshKeyboardMappings();
      }
      catch (Exception ex) {
        page.IsEnabled = false;
        keyboardStatus.Text = I18n.T("Keyboard mapping failed") + " " + ex.Message;
      }
    }

    /// <summary>Refreshes all toggles from the registry without firing effects or ordinary autosave.</summary>
    private void RefreshKeyboardMappings() {
      var selected = KeyboardMappingService.ReadSelection();
      keyboardUpdating = true;
      try {
        for (var index = 0; index < selected.Length; index++) keyboardChoices[index].IsChecked = selected[index];
        keyboardSelectAll.Tag = selected.Any(value => value) && !selected.All(value => value);
        keyboardSelectAll.IsChecked = selected.All(value => value) ? true : selected.Any(value => value) ? (bool?)null : false;
      } finally { keyboardUpdating = false; }
    }

    /// <summary>Applies one checkbox change and prevents it from entering portable settings autosave.</summary>
    private async void KeyboardMappingChanged(object sender, RoutedEventArgs e) {
      e.Handled = true;
      if (keyboardUpdating || keyboardBusy || !IsLoaded) return;
      await ApplyKeyboardMappings(keyboardChoices.Select(input => input.IsChecked == true).ToArray());
    }

    /// <summary>Applies or restores the Caps Lock mapping and four live hook mappings together.</summary>
    private async void KeyboardSelectAllChanged(object sender, RoutedEventArgs e) {
      e.Handled = true;
      if (keyboardUpdating || keyboardBusy || !IsLoaded) return;
      // Clicking a partially selected group selects all rather than clearing individual choices.
      var selectAll = (bool)keyboardSelectAll.Tag || keyboardSelectAll.IsChecked == true;
      await ApplyKeyboardMappings(Enumerable.Repeat(selectAll, keyboardChoices.Length).ToArray());
    }

    /// <summary>Runs the backed-up registry effect off the UI thread and reconciles toggles on every outcome.</summary>
    private async Task<bool> ApplyKeyboardMappings(bool[] selected) {
      if (saving || keyboardBusy) { RefreshKeyboardMappings(); return false; }
      keyboardBusy = true;
      saving = true;
      Sections.IsEnabled = Navigation.IsEnabled = false;
      RestoreSectionButton.IsEnabled = RestoreAllButton.IsEnabled = false;
      keyboardStatus.Text = I18n.T("Applying keyboard mappings...");
      var succeeded = false;
      var registryVersion = KeyboardMappingService.RegistryChangeVersion;
      try {
        var restartRequired = await Task.Run(() => KeyboardMappingService.Apply(selected));
        keyboardStatus.Text = restartRequired ? I18n.T("Keyboard mappings saved. Restart Windows to apply.")
          : I18n.T("Live keyboard mappings applied.");
        succeeded = true;
      } catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223) {
        keyboardStatus.Text = I18n.T("Keyboard mapping authorization canceled.");
      } catch (Exception ex) {
        Log.ErrorOnlyLog(ex);
        keyboardStatus.Text = I18n.T("Keyboard mapping failed") + " " + ex.Message;
      } finally {
        keyboardRestartPending |= KeyboardMappingService.RegistryChangeVersion != registryVersion;
        try { RefreshKeyboardMappings(); }
        catch (Exception ex) { keyboardStatus.Text = I18n.T("Keyboard mapping failed") + " " + ex.Message; succeeded = false; }
        Sections.IsEnabled = Navigation.IsEnabled = true;
        RestoreSectionButton.IsEnabled = string.IsNullOrWhiteSpace(SettingsSearch.Text);
        RestoreAllButton.IsEnabled = true;
        keyboardBusy = false;
        saving = false;
      }
      return succeeded;
    }

    /// <summary>Offers one restart on close only when this window leaves a changed system mapping.</summary>
    private void SettingsClosing(object sender, System.ComponentModel.CancelEventArgs e) {
      if (saving || keyboardBusy) { e.Cancel = true; return; }
      if (!AutoSave()) { e.Cancel = true; return; }
      if (!keyboardRestartPending) return;
      var changed = true;
      try {
        if (keyboardRegistryCaptured)
          changed = !KeyboardScancodeMap.ManagedEqual(keyboardRegistryAtOpen, KeyboardScancodeMap.Read());
      } catch (Exception ex) { Log.ErrorOnlyLog(ex); }
      keyboardRestartPending = false;
      if (changed) PromptKeyboardRestart();
    }

    /// <summary>Offers a Windows restart after a Caps Lock change or one-time legacy mapping restoration.</summary>
    private void PromptKeyboardRestart() {
      if (!ConfirmDialog.Show(this, I18n.T("Restart Windows"), I18n.T("Keyboard mapping restart prompt"),
          I18n.T("Restart Windows now"), I18n.T("Later"), confirmIsDefault: false)) return;
      if (!AutoSave()) return;
      try {
        using (var restart = Process.Start(new ProcessStartInfo {
          FileName = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "shutdown.exe"),
          Arguments = "/r /t 0",
          UseShellExecute = false,
          CreateNoWindow = true,
          WindowStyle = ProcessWindowStyle.Hidden,
          RedirectStandardOutput = true,
          RedirectStandardError = true
        })) {
          if (restart == null) throw new IOException("Windows restart did not start.");
          restart.WaitForExit();
          if (restart.ExitCode != 0) throw new IOException(restart.StandardError.ReadToEnd());
        }
      } catch (Exception ex) {
        Log.ErrorOnlyLog(ex);
        keyboardStatus.Text = I18n.T("Windows restart failed") + " " + ex.Message;
      }
    }

    /// <summary>Adds one validated form field to the current page.</summary>
    private void Field(string key, string label, UIElement input, string help = null) {
      var field = new FieldShell(label, input, help);
      pages[buildingSection].Children.Add(field); fields.Add(key, (field, buildingSection));
      searchableFields.Add(field);
    }

    /// <summary>Adds an ordinary single-line string value.</summary>
    private void Text(string key, string label, string value, Action<string> write) {
      var input = new TextBox { Text = value ?? "", MinHeight = 30, MinWidth = 260, MaxWidth = 400, HorizontalAlignment = HorizontalAlignment.Left }; input.SetResourceReference(StyleProperty, "SettingsTextInputStyle");
      Field(key, label, input); readers.Add(() => write(input.Text));
    }

    /// <summary>Adds an ordered picker while preserving the existing settings string format.</summary>
    private void FontChain(string key, string label, string value, Action<string> write, string help) {
      var input = new FontChainPicker(value);
      input.ValueChanged += (_, __) => QueueAutoSave();
      Field(key, label, input, help); readers.Add(() => write(input.Value));
    }

    /// <summary>Adds a Boolean using the application checkbox style.</summary>
    private void Check(string key, string label, bool value, Action<bool> write, string help = null, Func<bool> canUncheck = null) {
      var caption = FieldShell.SelectableText(label);
      var input = new CheckBox { IsChecked = value, VerticalAlignment = VerticalAlignment.Center };
      input.SetResourceReference(StyleProperty, "AppCheckBoxStyle");
      if (canUncheck != null) input.Unchecked += (_, __) => { if (!canUncheck()) input.IsChecked = true; };
      var row = new StackPanel { Orientation = Orientation.Horizontal };
      row.Children.Add(input);
      row.Children.Add(caption);
      UIElement content = row;
      if (!string.IsNullOrEmpty(help)) {
        var group = new StackPanel();
        group.Children.Add(row);
        var description = FieldShell.SelectableText(help);
        description.Margin = new Thickness(26, 4, 0, 0);
        description.SetResourceReference(TextBox.FontSizeProperty, "UiFontSizeSmall");
        description.SetResourceReference(TextBox.ForegroundProperty, "HelpTextBrush");
        group.Children.Add(description);
        content = group;
      }
      Field(key, "", content); readers.Add(() => write(input.IsChecked == true));
    }

    /// <summary>Adds a constrained native choice without a schema renderer.</summary>
    private void Choice(string key, string label, string value, string[] choices, Action<string> write, string help = null) {
      var labels = new[] { I18n.T("Follow system"),
        "English", "简体中文", "繁體中文", "Español", "日本語", "Deutsch", "Français", "한국어" };
      var items = choices.Select((choice, index) => new KeyValuePair<string, string>(choice, labels[index])).ToList();
      var input = new ComboBox { ItemsSource = items, SelectedValuePath = "Key", DisplayMemberPath = "Value", SelectedValue = value, MinHeight = 30 };
      input.DisplayMemberPath = null;
      input.SetResourceReference(ItemsControl.ItemTemplateProperty, "ChoiceLabelTemplate");
      input.SetResourceReference(StyleProperty, "SettingsComboBoxStyle");
      if (key == "Locale") {
        input.Width = 260;
        input.HorizontalAlignment = HorizontalAlignment.Left;
        input.SetResourceReference(ItemsControl.ItemContainerStyleProperty, "SettingsLanguageItemStyle");
      }
      Field(key, label, input, help); readers.Add(() => write(input.SelectedValue as string ?? ""));
    }

    /// <summary>Applies a theme choice and persists it with the rest of the form.</summary>
    private void ThemeChoice() {
      var options = new[] {
        new KeyValuePair<string, string>("system", I18n.T("Follow system")),
        new KeyValuePair<string, string>("dark", I18n.T("Dark")),
        new KeyValuePair<string, string>("light", I18n.T("Light"))
      };
      var input = new RadioChoiceGroup(options, draft.Theme);
      input.SelectionChanged += (_, __) => { draft.Theme = input.Value; ThemeManager.Apply(input.Value); ApplySettingsFilter(); QueueAutoSave(); };
      Field("Theme", I18n.T("Theme"), input);
      readers.Add(() => draft.Theme = input.Value);
    }

    /// <summary>Builds editable colors for both palettes while showing only the active palette.</summary>
    private void AppearanceColors() {
      appearanceColorHeading = new TextBlock { Margin = new Thickness(0, 24, 0, 8), FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
      appearanceColorHeading.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
      pages[buildingSection].Children.Add(appearanceColorHeading);
      var colors = new[] {
        new { Key = "TextPrimaryBrush", Label = I18n.T("Primary text") },
        new { Key = "MarkdownStrongBrush", Label = I18n.T("Bold Markdown text") },
        new { Key = "MarkdownMutedBrush", Label = I18n.T("Muted Markdown text") },
        new { Key = "CodeKeywordBrush", Label = I18n.T("Code keywords") },
        new { Key = "CodeCommentBrush", Label = I18n.T("Code comments") },
        new { Key = "CodeStringBrush", Label = I18n.T("Code strings") },
        new { Key = "StartupLinkBrush", Label = I18n.T("链接颜色") },
        new { Key = "StartupLinkHoverBrush", Label = I18n.T("链接悬停颜色") },
        new { Key = "StartupLinkPressedBrush", Label = I18n.T("链接按下颜色") }
      };
      var colorGrid = new Grid();
      colorGrid.ColumnDefinitions.Add(new ColumnDefinition());
      colorGrid.ColumnDefinitions.Add(new ColumnDefinition());
      colorGrid.ColumnDefinitions.Add(new ColumnDefinition());
      for (var row = 0; row < 3; row++) colorGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
      var colorCard = new Border { CornerRadius = new CornerRadius(6), Padding = new Thickness(10), Child = colorGrid };
      pages[buildingSection].Children.Add(FormActions.ValueCard(colorCard, reserveLeft: false));
      foreach (var theme in new[] { "dark", "light" }) {
        var palette = new ResourceDictionary { Source = new Uri("themes/Theme." + (theme == "dark" ? "Dark" : "Light") + ".xaml", UriKind.Relative) };
        var overrides = theme == "dark" ? draft.DarkColors : draft.LightColors;
        for (var index = 0; index < colors.Length; index++) {
          var color = colors[index];
          ColorField(theme, color.Key, color.Label, ((SolidColorBrush)palette[color.Key]).Color, overrides);
          var field = fields[(theme == "dark" ? "DarkColors." : "LightColors.") + color.Key].Field;
          pages[buildingSection].Children.Remove(field);
          field.Margin = new Thickness(0, 0, index < 3 ? 16 : 0, index % 3 < 2 ? 25 : 0);
          Grid.SetRow(field, index % 3);
          Grid.SetColumn(field, index / 3);
          colorGrid.Children.Add(field);
        }
      }
    }

    /// <summary>Edits a palette color as hex text or through the native color chooser.</summary>
    private void ColorField(string theme, string key, string label, Color fallback, Dictionary<string, string> overrides) {
      overrides.TryGetValue(key, out var saved);
      var builtIn = fallback.A == 255 ? $"#{fallback.R:X2}{fallback.G:X2}{fallback.B:X2}" : fallback.ToString();
      var input = new TextBox { Text = saved ?? builtIn, Width = 130, MinHeight = 30, MaxLength = 9,
        VerticalAlignment = VerticalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
        Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
      input.SetResourceReference(StyleProperty, "SettingsTextInputStyle");
      input.PreviewTextInput += (_, e) => e.Handled = e.Text == "#" || !CanEnterHexColor(input, e.Text);
      DataObject.AddPastingHandler(input, (_, e) => {
        var pasted = e.DataObject.GetDataPresent(DataFormats.UnicodeText)
          ? e.DataObject.GetData(DataFormats.UnicodeText) as string
          : e.DataObject.GetData(DataFormats.Text) as string;
        e.CancelCommand();
        if (pasted == null) return;
        var digits = pasted.Replace("#", "");
        if (CanEnterHexColor(input, digits)) input.SelectedText = digits;
      });
      var swatch = new Border { Width = 18, Height = 18, CornerRadius = new CornerRadius(9) };
      var button = new Button { Width = 34, Height = 34, Content = swatch,
        Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
      button.SetResourceReference(StyleProperty, "IconActionButtonStyle");
      button.ToolTip = I18n.T("Choose color");
      Action updateSwatch = () => {
        var text = NormalizeHexColor(input.Text);
        var valid = (text.Length == 7 || text.Length == 9) && text[0] == '#' && text.Skip(1).All(Uri.IsHexDigit);
        var color = valid ? (Color)ColorConverter.ConvertFromString(text) : fallback;
        swatch.Background = new SolidColorBrush(color);
      };
      input.TextChanged += (_, __) => {
        var normalized = "#" + input.Text.Replace("#", "");
        if (input.Text != normalized) {
          var caret = input.CaretIndex;
          input.Text = normalized;
          input.CaretIndex = Math.Max(1, Math.Min(normalized.Length, caret));
          return;
        }
        updateSwatch();
      };
      input.LostKeyboardFocus += (_, __) => input.Text = NormalizeHexColor(input.Text);
      button.Click += (_, __) => {
        var current = ((SolidColorBrush)swatch.Background).Color;
        var picker = new ColorSpectrumPicker(button, current, I18n.T("Done"), I18n.T("Saturation and brightness"), I18n.T("Hue"));
        var changed = false;
        picker.ColorChanged += color => {
          input.Text = color.A == 255 ? $"#{color.R:X2}{color.G:X2}{color.B:X2}" : $"#{color.A:X2}{color.R:X2}{color.G:X2}{color.B:X2}";
          changed = true;
        };
        picker.Closed += (_, __) => { if (changed) QueueAutoSave(); };
        picker.IsOpen = true;
      };
      var row = new StackPanel { Orientation = Orientation.Horizontal };
      row.Children.Add(button); row.Children.Add(input);
      var combined = new Border { Child = row, HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = new CornerRadius(6),
        BorderThickness = new Thickness(1), Padding = new Thickness(4, 0, 4, 0) };
      combined.SetResourceReference(Border.BorderBrushProperty, "SettingsInputBorderBrush");
      combined.Background = Brushes.Transparent;
      Field((theme == "dark" ? "DarkColors." : "LightColors.") + key, label, combined);
      readers.Add(() => {
        var colors = theme == "dark" ? draft.DarkColors : draft.LightColors;
        var text = NormalizeHexColor(input.Text);
        if (text == "#" || text == builtIn) colors.Remove(key);
        else colors[key] = text;
      });
      updateSwatch();
    }

    /// <summary>Expands three-digit hex colors and normalizes valid hex input on focus loss.</summary>
    private static string NormalizeHexColor(string value) {
      var text = (value ?? "").Trim();
      var digits = text.StartsWith("#", StringComparison.Ordinal) ? text.Substring(1) : text;
      if (digits.Length == 0) return "#";
      if ((digits.Length != 3 && digits.Length != 6 && digits.Length != 8) || digits.Any(c => !Uri.IsHexDigit(c))) return text;
      if (digits.Length == 3) digits = string.Concat(digits.Select(c => new string(c, 2)));
      return "#" + digits.ToUpperInvariant();
    }

    /// <summary>Limits typed or pasted colors to one optional prefix and hex digits.</summary>
    private static bool CanEnterHexColor(TextBox input, string inserted) {
      if (inserted == null) return false;
      var candidate = input.Text.Remove(input.SelectionStart, input.SelectionLength).Insert(input.SelectionStart, inserted);
      if (candidate.Length > 9) return false;
      var digits = candidate.StartsWith("#", StringComparison.Ordinal) ? candidate.Substring(1) : candidate;
      return digits.Length <= 8 && digits.All(Uri.IsHexDigit);
    }

    /// <summary>Shows the saved colors for the palette currently displayed by Windows.</summary>
    private void UpdateAppearanceColors() {
      if (appearanceColorHeading == null) return;
      var light = ThemeManager.Current == "light";
      appearanceColorHeading.Inlines.Clear();
      appearanceColorHeading.Inlines.Add(new Run(light ? I18n.T("Light theme colors") : I18n.T("Dark theme colors")));
      var description = new Run("  " + I18n.T("Leave empty to use the built-in default color.")) { FontWeight = FontWeights.Normal };
      description.SetResourceReference(TextElement.FontSizeProperty, "UiFontSizeSmall");
      description.SetResourceReference(TextElement.ForegroundProperty, "TextMutedBrush");
      appearanceColorHeading.Inlines.Add(description);
      foreach (var field in fields)
        if (field.Key.StartsWith("DarkColors.", StringComparison.Ordinal) || field.Key.StartsWith("LightColors.", StringComparison.Ordinal))
          field.Value.Field.Visibility = field.Key.StartsWith(light ? "LightColors." : "DarkColors.", StringComparison.Ordinal)
            ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Adds an explicit picker-only path.</summary>
    private void Path(string key, string label, string value, Action<string> write, bool directory = true, string help = null) {
      var input = new PathInput(directory) { Value = value, PickerTitle = label };
      if (key == "EditerPath") input.FileFilter = I18n.T("Windows executable (*.exe)|*.exe");
      if (help == null) help = I18n.T("Select an existing local path. It is checked when you leave the field.");
      Field(key, label, input, help);
      if (key != "Project.Nodejs" && key != "Project.Python" && key != "Project.Note") {
        var field = fields[key].Field;
        Action updateWarning = () => field.Warning = SettingsService.ValidateOptionalPath(input.Value, !directory);
        input.ValueChanged += (_, __) => updateWarning();
        updateWarning();
      }
      input.ValueChanged += (_, __) => QueueAutoSave();
      readers.Add(() => write(input.Value));
    }

    /// <summary>Adds an ordered scalar list with consumer-owned validation.</summary>
    private void List(string key, string label, List<string> value, Action<List<string>> write, bool directories = false, string help = null) {
      var processNames = key == "AutoCloseWindow.ProcessName" || key == "AutoCloseProcess" ||
        key == "AutoCloseProcessLostFocus" || key == "WithoutBackupPointProcess";
      var input = new MultiValueEditor(processNames ? value.Select(SettingsService.NormalizeProcessName) : value,
        directories ? SettingsService.ValidateDirectoryRow : null,
        directories ? new Func<string, string>(current => NativePathPicker.PickFolder(this, label, current)) : null,
        directories ? IconFont.directory : null, IconFont.clear,
        directories ? I18n.T("Browse folder") : null,
        I18n.T("Remove row"), processNames ? I18n.T("Process name") : label,
        itemWidth: key == "Search.Path" || key == "Search.PathRoot" ? 260
          : buildingSection == 4 || key == "WithoutBackupPointProcess" ? 210 : 0, validationIsWarning: directories);
      input.ValuesCommitted += (_, __) => QueueAutoSave();
      if (processNames) input.AddHandler(UIElement.LostKeyboardFocusEvent,
        new KeyboardFocusChangedEventHandler((_, e) => {
          if (e.OriginalSource is TextBox box) box.Text = SettingsService.NormalizeProcessName(box.Text);
        }));
      var card = new Border { CornerRadius = new CornerRadius(6), Padding = new Thickness(10), Child = input };
      Field(key, label, FormActions.ValueCard(card, reserveLeft: false), help);
      readers.Add(() => write(processNames ? input.Values.Select(SettingsService.NormalizeProcessName).ToList() : input.Values));
    }

    /// <summary>Edits synonym groups with the reusable nested value editor.</summary>
    private void BuildSynonyms() {
      var input = new GroupedValuesEditor(draft.Synonym,
        index => string.Format(I18n.T("Group {0}"), index),
        I18n.T("Add synonym group"),
        I18n.T("Remove group"),
        I18n.T("Remove word"),
        I18n.T("Enter word..."),
        removeGroupIcon: IconFont.clear, removeValueIcon: IconFont.clear);
      input.ValuesCommitted += (_, __) => QueueAutoSave();
      Field("Synonym", I18n.T("Synonym groups"), input,
        I18n.T("Words in the same group are synonyms for command search and matching. For example, group 'folder' and 'directory' to find commands using either word."));
      readers.Add(() => draft.Synonym = input.Values);
    }

    /// <summary>Edits named regular expressions with explicit name and pattern inputs.</summary>
    private void BuildRegex() {
      var container = new StackPanel();
      var header = new Grid { Margin = new Thickness(5, 10, 5, 4) };
      header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
      header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(5, GridUnitType.Star) });
      header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
      var nameLabel = FieldShell.SelectableText(I18n.T("Name"));
      var patternLabel = FieldShell.SelectableText(I18n.T("Regular expression"));
      Grid.SetColumn(patternLabel, 1);
      header.Children.Add(nameLabel); header.Children.Add(patternLabel);
      var rows = new StackPanel();
      var tableContents = new StackPanel();
      tableContents.Children.Add(header); tableContents.Children.Add(rows);
      var table = new Border { Child = tableContents, CornerRadius = new CornerRadius(6) };
      container.Children.Add(FormActions.ValueCard(table, reserveLeft: false));
      foreach (var pair in draft.DefaultRegexp) AddRegex(rows, pair.Key, pair.Value);
      AddRegex(rows, "", "", true);
      Field("DefaultRegexp", I18n.T("Named regular expressions"), container,
        I18n.T("Each name maps to a regular expression. Built-in rules include js, java, go, py and c#."));
      readers.Add(() => {
        var result = new Dictionary<string, string>();
        foreach (Border row in rows.Children) {
          var pair = ((TextBox Name, TextBox Pattern))row.Tag;
          if (string.IsNullOrWhiteSpace(pair.Name.Text) && string.IsNullOrWhiteSpace(pair.Pattern.Text)) continue;
          var name = pair.Name.Text.Trim();
          if (result.ContainsKey(name)) throw new ArgumentException("DefaultRegexp");
          result.Add(name, pair.Pattern.Text);
        }
        draft.DefaultRegexp = result;
      });
    }

    /// <summary>Adds a compact row and promotes the trailing blank row when either cell is edited.</summary>
    private void AddRegex(StackPanel rows, string name, string pattern, bool placeholder = false) {
      var row = new Border { Padding = new Thickness(5, 4, 5, 4) };
      var cells = new Grid();
      cells.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
      cells.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(5, GridUnitType.Star) });
      cells.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
      var nameInput = new TextBox { Text = name, MinHeight = 26, Margin = new Thickness(0, 0, 8, 0) };
      var patternInput = new TextBox { Text = pattern, MinHeight = 26, Margin = new Thickness(0, 0, 6, 0) };
      nameInput.SetResourceReference(StyleProperty, "SettingsTextInputStyle");
      patternInput.SetResourceReference(StyleProperty, "SettingsTextInputStyle");
      System.Windows.Automation.AutomationProperties.SetName(nameInput, I18n.T("Name"));
      System.Windows.Automation.AutomationProperties.SetName(patternInput, I18n.T("Regular expression"));
      Grid.SetColumn(patternInput, 1);
      var remove = FormActions.IconButton(IconFont.clear, I18n.T("Delete"), () => { rows.Children.Remove(row); QueueAutoSave(); });
      remove.Visibility = placeholder ? Visibility.Hidden : Visibility.Visible;
      Grid.SetColumn(remove, 2);
      cells.Children.Add(nameInput); cells.Children.Add(patternInput); cells.Children.Add(remove);
      row.Child = cells; row.Tag = (nameInput, patternInput); rows.Children.Add(row);
      System.Windows.Controls.TextChangedEventHandler clearEmpty = (_, __) => {
        if (string.IsNullOrWhiteSpace(nameInput.Text) && string.IsNullOrWhiteSpace(patternInput.Text)) rows.Children.Remove(row);
      };
      if (placeholder) {
        System.Windows.Controls.TextChangedEventHandler changed = null;
        changed = (_, __) => {
          if (string.IsNullOrWhiteSpace(nameInput.Text) && string.IsNullOrWhiteSpace(patternInput.Text)) return;
          nameInput.TextChanged -= changed; patternInput.TextChanged -= changed;
          nameInput.TextChanged += clearEmpty; patternInput.TextChanged += clearEmpty;
          remove.Visibility = Visibility.Visible;
          AddRegex(rows, "", "", true);
        };
        nameInput.TextChanged += changed; patternInput.TextChanged += changed;
      } else { nameInput.TextChanged += clearEmpty; patternInput.TextChanged += clearEmpty; }
    }

    /// <summary>Collects the current form values into its detached draft.</summary>
    private bool ReadDraft() {
      foreach (var field in fields.Values) field.Field.Error = "";
      var valid = true;
      foreach (var read in readers) {
        try { read(); }
        catch (ArgumentException) { valid = false; }
      }
      if (!valid) ShowErrors(new Dictionary<string, string> { ["DefaultRegexp"] = I18n.T("Expression names must be unique.") });
      return valid;
    }

    /// <summary>Displays complete-model validation at its corresponding field and page.</summary>
    private void ShowErrors(Dictionary<string, string> errors) {
      foreach (var field in fields.Values) field.Field.Error = "";
      for (var i = 0; i < navigation.Count; i++) ((TextBlock)navigation[i].Content).Text = sectionNames[i];
      FieldShell first = null; var firstSection = selectedSection;
      var otherErrors = new List<string>();
      foreach (var error in errors) {
        var match = fields.Keys.OrderByDescending(key => key.Length).FirstOrDefault(key => error.Key == key || error.Key.StartsWith(key + ".") || error.Key.StartsWith(key + "["));
        if (match == null) { otherErrors.Add(error.Value); continue; }
        var field = fields[match];
        var editor = field.Field.Children.OfType<MultiValueEditor>().FirstOrDefault()
          ?? field.Field.Children.OfType<Border>().Select(border => border.Child).OfType<MultiValueEditor>().FirstOrDefault();
        var grouped = field.Field.Children.OfType<GroupedValuesEditor>().FirstOrDefault();
        var start = match.Length + 1;
        var indices = error.Key.Substring(match.Length).Split('[', ']');
        if (grouped != null && indices.Length == 5 && int.TryParse(indices[1], out var groupIndex) &&
            int.TryParse(indices[3], out var valueIndex)) grouped.SetError(groupIndex, valueIndex, error.Value);
        else if (editor != null && error.Key.Length > start && error.Key[match.Length] == '[' &&
            int.TryParse(error.Key.Substring(start).TrimEnd(']'), out var rowIndex)) editor.SetError(rowIndex, error.Value);
        else field.Field.Error += (string.IsNullOrEmpty(field.Field.Error) ? "" : "\n") + error.Value;
        ((TextBlock)navigation[field.Section].Content).Text = sectionNames[field.Section] + " !";
        if (first == null) { first = field.Field; firstSection = field.Section; }
      }
      var message = I18n.T("Check the highlighted settings.");
      if (otherErrors.Count != 0) message += "\n" + string.Join("\n", otherErrors.Distinct());
      SetStatus(message);
      if (first != null) { SettingsSearch.Clear(); SelectSection(firstSection); first.BringIntoView(); }
    }

    /// <summary>Schedules persistence after a completed control change.</summary>
    private void QueueAutoSave() {
      if (!IsLoaded || saving || closed) return;
      dirty = true;
      if (saveQueued) return;
      saveQueued = true;
      queuedSaveStartedAt = Stopwatch.GetTimestamp();
      Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => {
        saveQueued = false;
        if (IsLoaded && !closed) AutoSave();
      }));
    }

    /// <summary>Validates and applies completed edits without replacing the active controls.</summary>
    private bool AutoSave() {
      if (saving) return false;
      if (!dirty) return true;
      if (SettingsService.RecoveryRequired && !allowSettingsRecovery) {
        SetStatus(I18n.T("Import a settings backup or explicitly confirm reconfiguration before saving."));
        return false;
      }
      if (!ReadDraft()) return false;
      var errors = SettingsService.Validate(draft);
      if (errors.Count != 0) { ShowErrors(errors); return false; }
      if (!SettingsService.RecoveryRequired && JToken.DeepEquals(JToken.FromObject(draft), JToken.FromObject(SettingsService.CreateDraft()))) {
        queuedSaveStartedAt = 0;
        dirty = false;
        return true;
      }
      saving = true;
      var queued = false;
      try {
        var oldLocale = Settings.Locale;
        if (draft.Locale != SettingsService.Snapshot().Locale) {
          Sections.IsEnabled = Navigation.IsEnabled = false;
          queued = true;
          _ = SaveLocaleAsync(draft.Clone(), oldLocale);
        } else {
          queuedSaveStartedAt = 0;
          CompleteAutoSave(SettingsService.Save(draft, allowSettingsRecovery), oldLocale);
        }
        return !queued;
      } catch {
        SetStatus(I18n.T("Settings could not be applied. Your edits remain available."));
        return false;
      } finally { if (!queued) saving = false; }
    }

    /// <summary>Keeps protected locale persistence off the dispatcher while activating committed settings on it.</summary>
    private async Task SaveLocaleAsync(SettingsModel value, string oldLocale) {
      var sequence = ++localeSaveSequence;
      var locale = I18n.NormalizeLocale(value.Locale);
      var mode = string.IsNullOrWhiteSpace(value.Locale) ? "system" : "explicit";
      var elapsed = Stopwatch.StartNew();
      var phase = "commit";
      var committed = false;
      var queuedMs = queuedSaveStartedAt == 0 ? 0 : (Stopwatch.GetTimestamp() - queuedSaveStartedAt) * 1000 / Stopwatch.Frequency;
      queuedSaveStartedAt = 0;
      TraceLocaleSave(sequence, locale, mode, "queue", queuedMs, "ok");
      long workerFinished = 0;
      try {
        if (!JapaneseSearchManager.EnsureLocale(value.Locale, this)) {
          RestoreUncommittedLocale();
          SetStatus(I18n.T("Language change canceled. Your previous language is still active."));
          return;
        }
        elapsed.Restart();
        var saved = await SettingsService.CommitAsync(value, (part, milliseconds, status) => {
          if (part == "worker-total") Interlocked.Exchange(ref workerFinished, Stopwatch.GetTimestamp());
          TraceCommitSave(sequence, part, milliseconds, status);
        }, allowSettingsRecovery);
        var finished = Interlocked.Read(ref workerFinished);
        if (finished != 0) TraceCommitSave(sequence, "dispatcher-resume",
          (Stopwatch.GetTimestamp() - finished) * 1000 / Stopwatch.Frequency, "ok");
        committed = true;
        TraceLocaleSave(sequence, locale, mode, phase, elapsed.ElapsedMilliseconds, "ok");
        phase = "activate";
        elapsed.Restart();
        var failed = Settings.Activate(saved.Old, saved.Next);
        TraceLocaleSave(sequence, locale, mode, phase, elapsed.ElapsedMilliseconds,
          failed.Any(name => name != "nodejs_restart" && name != "python_restart") ? "failed" : "ok");
        phase = "form";
        elapsed.Restart();
        CompleteAutoSave(failed, oldLocale);
        TraceLocaleSave(sequence, locale, mode, phase, elapsed.ElapsedMilliseconds, "ok");
        elapsed.Restart();
        Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() => {
          if (!closed) TraceLocaleSave(sequence, locale, mode, "dispatcher-idle", elapsed.ElapsedMilliseconds, "ok");
        }));
      } catch {
        var finished = Interlocked.Read(ref workerFinished);
        if (phase == "commit" && finished != 0) TraceCommitSave(sequence, "dispatcher-resume",
          (Stopwatch.GetTimestamp() - finished) * 1000 / Stopwatch.Frequency, "failed");
        TraceLocaleSave(sequence, locale, mode, phase, elapsed.ElapsedMilliseconds, "failed");
        if (committed) { draft = SettingsService.CreateDraft(); dirty = false; }
        else RestoreUncommittedLocale();
        SetStatus(!committed ? I18n.T("Settings could not be applied. Your edits remain available.")
          : string.Format(I18n.T("{0} could not be applied. Settings were saved."), SubsystemLabel("runtime")));
      } finally {
        Sections.IsEnabled = Navigation.IsEnabled = true;
        saving = false;
      }
    }

    /// <summary>Restores the persisted locale control while retaining unrelated uncommitted edits.</summary>
    private void RestoreUncommittedLocale() {
      draft.Locale = SettingsService.Snapshot().Locale;
      BuildForm();
      dirty = !JToken.DeepEquals(JToken.FromObject(draft), JToken.FromObject(SettingsService.CreateDraft()));
    }

    /// <summary>Refreshes the form only from the committed snapshot and preserves existing subsystem warnings.</summary>
    private void CompleteAutoSave(List<string> failed, string oldLocale) {
      var recovered = allowSettingsRecovery;
      allowSettingsRecovery = false;
      var restart = failed.Where(name => name == "nodejs_restart" || name == "python_restart").ToList();
      failed = failed.Except(restart).ToList();
      draft = SettingsService.CreateDraft();
      dirty = false;
      if (recovered || I18n.NormalizeLocale(draft.Locale) != oldLocale) BuildForm();
      for (var i = 0; i < navigation.Count; i++) ((TextBlock)navigation[i].Content).Text = sectionNames[i];
      var message = failed.Count == 0 ? "" : string.Format(I18n.T("{0} could not be applied. Settings were saved."),
        string.Join(", ", failed.Select(SubsystemLabel).Distinct()));
      SetStatus(message, warning: failed.Contains("autorun"));
      if (restart.Count != 0) {
        RestartStatus.Text = I18n.T("Restart the application to apply saved directory changes.");
        RestartBanner.Visibility = Visibility.Visible;
      }
    }

    /// <summary>Applies the theme's warning color only while a warning occupies the settings status line.</summary>
    private void SetStatus(string message, bool warning = false) {
      if (warning) Status.SetResourceReference(Control.ForegroundProperty, "StatusWarningBrush");
      else Status.ClearValue(Control.ForegroundProperty);
      Status.Text = message;
    }

    /// <summary>Records fixed locale-save stages without configuration contents, paths or exception details.</summary>
    private static void TraceLocaleSave(long sequence, string locale, string mode, string phase, long elapsedMs, string status) {
      if (!AppUpdates.DiagnosticTimingEnabled && status == "ok") return;
      try {
        Log.log.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture,
          "SETTINGS-LOCALE sequence={0};locale={1};mode={2};phase={3};elapsedMs={4};status={5}",
          sequence, locale, mode, phase, Math.Max(0, elapsedMs), status));
      } catch { }
    }

    /// <summary>Separates fixed protected-save waits from dispatcher resumption without exposing saved values.</summary>
    private static void TraceCommitSave(long sequence, string phase, long elapsedMs, string status) {
      if (!AppUpdates.DiagnosticTimingEnabled && status == "ok") return;
      try {
        Log.log.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture,
          "SETTINGS-COMMIT sequence={0};phase={1};elapsedMs={2};status={3}",
          sequence, phase, Math.Max(0, elapsedMs), status));
      } catch { }
    }

    /// <summary>Reports completion of the background command translation refresh.</summary>
    private void OnLocalizedCommandsRefreshed(bool succeeded) {
      if (closed) return;
      var failure = string.Format(I18n.T("{0} could not be applied. Settings were saved."), SubsystemLabel("commands"));
      if (!succeeded) SetStatus(failure);
      else if (Status.Text == failure) SetStatus("");
    }

    /// <summary>Names a failed refresh without exposing internal exception details.</summary>
    private string SubsystemLabel(string name) {
      switch (name) {
        case "theme": return I18n.T("Theme");
        case "font": return I18n.T("Fonts");
        case "sound": return I18n.T("Sound");
        case "nodejs": return "Node.js";
        case "nodejs_restart": return "Node.js";
        case "python": return "Python";
        case "python_restart": return "Python";
        case "hexo_notes": return "Hexo";
        case "batch": return I18n.T("Batch commands");
        case "commands": return I18n.T("Search and matching");
        case "notes": return I18n.T("Notes");
        case "autorun": return I18n.T("Windows startup");
        case "taskbar": return I18n.T("Control taskbar visibility");
        default: return I18n.T("Application settings");
      }
    }

    /// <summary>Runs the existing restart command only after an explicit user confirmation.</summary>
    private void Restart_Click(object sender, RoutedEventArgs e) {
      if (saving || !AutoSave() || !Confirm(I18n.T("Restart the application with the current settings now?"))) return;
      F.Restart();
    }

    /// <summary>Opens the vault's native password setup or change dialog.</summary>
    private void MasterPassword_Click(object sender, RoutedEventArgs e) {
      if (saving || SettingsService.RecoveryRequired) return;
      RecoveryPasswordDialog.Show(this, CredentialVault.Instance);
    }

    /// <summary>Exports the committed configuration as a readable portable file.</summary>
    private void ExportSettings_Click(object sender, RoutedEventArgs e) {
      if (SettingsService.RecoveryRequired) {
        SetStatus(I18n.T("Import a settings backup or explicitly confirm reconfiguration before saving."));
        return;
      }
      if (saving || !AutoSave()) return;
      var dialog = new SaveFileDialog {
        Title = I18n.T("Export settings"),
        Filter = I18n.T("Fast settings (*.fastsettings)|*.fastsettings"), DefaultExt = ".fastsettings",
        AddExtension = true, FileName = "fast-settings.fastsettings"
      };
      if (dialog.ShowDialog(this) != true) return;
      try {
        SettingsService.ExportPortable(dialog.FileName);
        SetStatus(I18n.T("Settings exported."));
      } catch {
        SetStatus(I18n.T("Settings export failed. Check the file location and try again."));
      }
    }

    /// <summary>Stages a validated portable configuration and replaces current settings after confirmation.</summary>
    private void ImportSettings_Click(object sender, RoutedEventArgs e) {
      if (saving) return;
      var path = NativePathPicker.PickFile(this,
        I18n.T("Import settings"),
        I18n.T("FastGoTo backups|*.fastsettings;*.fgbackup"));
      if (path == null) return;
      if (string.Equals(System.IO.Path.GetExtension(path), ".fgbackup", StringComparison.OrdinalIgnoreCase)) {
        UnifiedConfigurationRecovery.Start(this, () => {
          draft = SettingsService.CreateDraft();
          dirty = false;
          BuildForm();
        }, path);
        return;
      }
      SettingsModel imported = null;
      try {
        if (SettingsService.IsEncryptedPortable(path)) {
          if (!RecoveryPasswordDialog.ShowPassword(this,
            I18n.T("Unlock settings file"),
            I18n.T("Enter the migration password used when exporting this file."),
            I18n.T("Import"),
            password => imported = SettingsService.ImportPortable(path, password),
            I18n.T("Cannot unlock settings file. Check the password and file."))) return;
        } else imported = SettingsService.ImportPortable(path);
      } catch {
        SetStatus(I18n.T("Settings import failed. Check the file."));
        return;
      }
      var replaced = SettingsService.RemapUnavailablePortablePaths(imported, SettingsService.CreateDraft());
      if (replaced.Count != 0 && !Confirm(I18n.T("Some folders in this backup are unavailable. Use current local folders where available, otherwise leave them empty? You can select new folders after import. The backup file is unchanged.") +
          "\n\n" + string.Join("\n", replaced.Select(item => item.Key + ": " + item.Value)))) return;
      if (!Confirm(I18n.T("Replace all current settings with this file?"))) return;
      allowSettingsRecovery = SettingsService.RecoveryRequired;
      draft = imported;
      BuildForm();
      dirty = true;
      if (AutoSave() && Status.Text.Length == 0) SetStatus(I18n.T("Settings imported."));
    }

    /// <summary>Requires explicit approval to replace unavailable settings while retaining their original records.</summary>
    private void Reconfigure_Click(object sender, RoutedEventArgs e) {
      if (saving || !Confirm(I18n.T("Use the displayed settings and retain the original protected records? This does not recover missing values. Import an existing settings backup instead if you have one."))) return;
      allowSettingsRecovery = true;
      dirty = true;
      AutoSave();
    }

    /// <summary>Restores only the selected draft section after naming the affected page.</summary>
    private async void RestoreSection_Click(object sender, RoutedEventArgs e) {
      if (saving) return;
      if (selectedSection == 5) {
        if (!saving && Confirm(I18n.T("Restore keyboard mappings now?")))
          await ApplyKeyboardMappings(new bool[KeyboardScancodeMap.Sources.Length]);
        return;
      }
      var section = selectedSection;
      if (!ReadDraft() && section != 1 && section != 3) return;
      SelectSection(section);
      if (!Confirm(I18n.T("Restore defaults for this section?") + "\n" + sectionNames[selectedSection])) return;
      var defaults = SettingsModel.CreateDefaults();
      switch (selectedSection) {
        case 0:
          draft.Locale = defaults.Locale;
          draft.IsAutoRun = defaults.IsAutoRun; draft.AutoHideTaskbar = defaults.AutoHideTaskbar;
          draft.EnableRest = defaults.EnableRest;
          draft.EnableFJShortcuts = defaults.EnableFJShortcuts;
          draft.EnableShiftTapShortcuts = defaults.EnableShiftTapShortcuts;
          draft.EnableShiftF13Shortcuts = defaults.EnableShiftF13Shortcuts;
          draft.IsQuiet = defaults.IsQuiet; draft.EnableCtrlSpace = defaults.EnableCtrlSpace; break;
        case 1:
          draft.Theme = defaults.Theme; draft.Font = defaults.Font; draft.CodeFont = defaults.CodeFont;
          draft.DarkColors = defaults.DarkColors; draft.LightColors = defaults.LightColors; break;
        case 2: draft.Project = defaults.Project; draft.EditerPath = defaults.EditerPath; break;
        case 3: draft.Search = defaults.Search; draft.Synonym = defaults.Synonym; draft.DefaultRegexp = defaults.DefaultRegexp; break;
        case 4:
          draft.AutoCloseWindow = defaults.AutoCloseWindow; draft.AutoCloseWindowLater = defaults.AutoCloseWindowLater; draft.AutoCloseProcess = defaults.AutoCloseProcess;
          draft.AutoCloseProcessLostFocus = defaults.AutoCloseProcessLostFocus; draft.WithoutBackupPointProcess = defaults.WithoutBackupPointProcess; break;
      }
      BuildForm(); dirty = true; AutoSave();
    }

    /// <summary>Restores all draft values only after explicit confirmation.</summary>
    private async void RestoreAll_Click(object sender, RoutedEventArgs e) {
      if (saving || !Confirm(I18n.T("Restore all settings and keyboard mappings now?"))) return;
      if (!await ApplyKeyboardMappings(new bool[KeyboardScancodeMap.Sources.Length])) return;
      var revision = draft.Revision;
      draft = SettingsModel.CreateDefaults(); draft.Revision = revision; BuildForm(); dirty = true; AutoSave();
    }

    /// <summary>Requests confirmation for an explicit destructive draft operation.</summary>
    private bool Confirm(string message) {
      return ConfirmDialog.Show(this, Title, message, I18n.T("Confirm"), I18n.T("Cancel"));
    }

    /// <summary>Updates the title action for the current window state and draft locale.</summary>
    private void UpdateMaximizeButton() {
      var maximized = WindowState == WindowState.Maximized;
      SettingsShadow.Visibility = maximized ? Visibility.Collapsed : Visibility.Visible;
      SettingsSurface.Margin = maximized ? new Thickness(0) : new Thickness(12);
      SettingsSurface.CornerRadius = maximized ? new CornerRadius(0) : new CornerRadius(8);
      Sidebar.CornerRadius = maximized ? new CornerRadius(0) : new CornerRadius(0, 0, 0, 8);
      TitleActions.Margin = maximized ? new Thickness(0) : new Thickness(0, 12, 12, 0);
      ResizeHandles.Visibility = maximized ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>Resizes the transparent window from its sides and corners.</summary>
    private void Resize_DragDelta(object sender, DragDeltaEventArgs e) {
      if (WindowState != WindowState.Normal) return;
      var edge = (string)((Thumb)sender).Tag;
      if (edge.Contains("L")) {
        var delta = Math.Min(e.HorizontalChange, ActualWidth - MinWidth);
        Left += delta; Width = ActualWidth - delta;
      } else if (edge.Contains("R")) Width = Math.Max(MinWidth, ActualWidth + e.HorizontalChange);
      if (edge.Contains("T")) {
        var delta = Math.Min(e.VerticalChange, ActualHeight - MinHeight);
        Top += delta; Height = ActualHeight - delta;
      } else if (edge.Contains("B")) Height = Math.Max(MinHeight, ActualHeight + e.VerticalChange);
    }

    /// <summary>Records a title click so dragging starts only after the pointer moves.</summary>
    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) {
      var header = (UIElement)sender;
      if (e.ClickCount == 2) {
        headerDragStart = null;
        header.ReleaseMouseCapture();
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
      } else if (e.LeftButton == MouseButtonState.Pressed) {
        headerDragStart = e.GetPosition(header);
        header.CaptureMouse();
      }
      e.Handled = true;
    }

    /// <summary>Starts moving the window after a deliberate title drag.</summary>
    private void Header_MouseMove(object sender, MouseEventArgs e) {
      if (headerDragStart == null || e.LeftButton != MouseButtonState.Pressed || WindowState != WindowState.Normal) return;
      var header = (UIElement)sender;
      var point = e.GetPosition(header);
      if (Math.Abs(point.X - headerDragStart.Value.X) < SystemParameters.MinimumHorizontalDragDistance &&
          Math.Abs(point.Y - headerDragStart.Value.Y) < SystemParameters.MinimumVerticalDragDistance) return;
      headerDragStart = null;
      header.ReleaseMouseCapture();
      DragMove();
      e.Handled = true;
    }

    /// <summary>Ends a title click without moving the window.</summary>
    private void Header_MouseLeftButtonUp(object sender, MouseButtonEventArgs e) {
      headerDragStart = null;
      ((UIElement)sender).ReleaseMouseCapture();
      e.Handled = true;
    }

    /// <summary>Disables Tab focus traversal in the settings window.</summary>
    private void Window_PreviewKeyDown(object sender, KeyEventArgs e) {
      if (e.Key == Key.Tab) e.Handled = true;
    }

    /// <summary>Suppresses WPF focus adorners for controls in this settings window.</summary>
    private void Window_PreviewGotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) {
      if (e.NewFocus is FrameworkElement element) element.FocusVisualStyle = null;
    }

    /// <summary>Closes the settings editor after its pending edit is applied.</summary>
    private void Window_KeyDown(object sender, KeyEventArgs e) {
      if (e.Key == Key.Escape && !saving) {
        if (SettingsSearch.Text.Length != 0) SettingsSearch.Clear();
        else Close();
        e.Handled = true;
      }
    }

  }
}
