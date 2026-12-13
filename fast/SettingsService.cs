using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using FastBroker;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using YamlDotNet.RepresentationModel;

namespace fast {
  /// <summary>Loads, validates and commits the complete local configuration.</summary>
  internal static partial class SettingsService {
    private const int MaxPortableSettingsBytes = 8 * 1024 * 1024;
    private const int MaxPortableFileBytes = 16 * 1024 * 1024;
    private static readonly byte[] PortableMagic = Encoding.ASCII.GetBytes("FASTCFG1");
    private static readonly byte[] PortableContext = Encoding.ASCII.GetBytes("Fast.Settings.Portable.v1");
    private static readonly object Sync = new object();
    [ThreadStatic] private static Action<string, long, string> commitMeasured;
    private static volatile SettingsModel current = SettingsModel.CreateDefaults();
    private static volatile bool loaded;
    private static bool pendingLegacyDelete;
    private static bool recoveryRequired;
    internal static bool RecoveryRequired { get { EnsureLoaded(); return recoveryRequired; } }
    private static readonly List<string> UnknownLegacyKeys = new List<string>();
    private static string startupMessage;
    internal static event Action HexoContentSourceAdopted;
    public static string StartupMessage { get { return Localize(startupMessage); } private set { startupMessage = value; } }

    /// <summary>Gets an independent edit draft.</summary>
    public static SettingsModel CreateDraft() { return Snapshot().Clone(); }

    /// <summary>Exports the complete configuration as bounded readable JSON.</summary>
    public static void ExportPortable(string path) {
      if (RecoveryRequired) throw new InvalidOperationException("Settings recovery is required.");
      var portable = JObject.FromObject(CreateDraft());
      ((JObject)portable["Project"]).Remove("HexoContentSourceAdopted");
      var bytes = Encoding.UTF8.GetBytes(portable.ToString(Formatting.Indented));
      if (bytes.Length > MaxPortableSettingsBytes) throw new InvalidDataException("Settings export is too large.");
      var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
      try {
        using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
          stream.Write(bytes, 0, bytes.Length);
          stream.Flush(true);
        }
        if (File.Exists(path)) File.Replace(temporary, path, null);
        else File.Move(temporary, path);
      } finally {
        if (File.Exists(temporary)) File.Delete(temporary);
      }
    }

    /// <summary>Checks whether a file uses the earlier password-protected package format.</summary>
    public static bool IsEncryptedPortable(string path) {
      using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)) {
        if (stream.Length < PortableMagic.Length || stream.Length > MaxPortableFileBytes) return false;
        var header = new byte[PortableMagic.Length];
        return stream.Read(header, 0, header.Length) == header.Length && header.SequenceEqual(PortableMagic);
      }
    }

    /// <summary>Reads and validates a plain JSON configuration without changing active settings.</summary>
    public static SettingsModel ImportPortable(string path) {
      using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
      using (var reader = new StreamReader(stream, new UTF8Encoding(false, true), true)) {
        if (stream.Length == 0 || stream.Length > MaxPortableSettingsBytes) throw new InvalidDataException("Invalid settings package.");
        return ParsePortableSettings(JObject.Parse(reader.ReadToEnd()));
      }
    }

    /// <summary>Reads an earlier password-protected package for backward compatibility.</summary>
    public static SettingsModel ImportPortable(string path, SecureString password) {
      byte[] key = null, plain = null, encrypted = null;
      try {
        byte[] salt;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var reader = new BinaryReader(stream, Encoding.UTF8, true)) {
          if (stream.Length < 32 || stream.Length > MaxPortableFileBytes)
            throw new InvalidDataException("Invalid settings package.");
          if (!reader.ReadBytes(PortableMagic.Length).SequenceEqual(PortableMagic) || reader.ReadInt32() != 1)
            throw new InvalidDataException("Invalid settings package.");
          salt = reader.ReadBytes(16);
          var length = reader.ReadInt32();
          if (salt.Length != 16 || length <= 0 || length != stream.Length - stream.Position)
            throw new InvalidDataException("Invalid settings package.");
          encrypted = reader.ReadBytes(length);
        }
        key = CredentialVault.RecoveryKey(password, salt);
        plain = CredentialVault.DecryptValue(key, encrypted, PortableContext);
        if (plain.Length > MaxPortableSettingsBytes) throw new InvalidDataException("Settings package is too large.");
        return ParsePortableSettings(JObject.Parse(Encoding.UTF8.GetString(plain)));
      } finally {
        if (key != null) Array.Clear(key, 0, key.Length);
        if (plain != null) Array.Clear(plain, 0, plain.Length);
        if (encrypted != null) Array.Clear(encrypted, 0, encrypted.Length);
      }
    }

    /// <summary>Applies strict shape and value checks to either portable file format.</summary>
    private static SettingsModel ParsePortableSettings(JObject json) {
      var model = ValidateBackupSettings(json);
      model.Revision = CreateDraft().Revision;
      return model;
    }

    /// <summary>Validates backup settings without reading active settings or requiring old folders to exist.</summary>
    internal static SettingsModel ValidateBackupSettings(JObject json) {
      if (json == null || Encoding.UTF8.GetByteCount(json.ToString(Formatting.None)) > MaxPortableSettingsBytes)
        throw new InvalidDataException("Invalid settings package.");
      var detached = (JObject)json.DeepClone();
      NormalizeStoredJson(detached);
      var model = detached.ToObject<SettingsModel>(JsonSerializer.Create(
        new JsonSerializerSettings { MissingMemberHandling = MissingMemberHandling.Error }));
      if (Validate(model, false).Count != 0) throw new InvalidDataException("Invalid settings package.");
      return model;
    }

    /// <summary>Exports preferences without copying machine-local takeover receipts.</summary>
    internal static JObject ToBackupSettings(SettingsModel model) {
      var json = JObject.FromObject(model);
      ((JObject)json["Project"]).Remove("HexoContentSourceAdopted");
      ValidateBackupSettings(json);
      return json;
    }

    /// <summary>Captures startup defaults only when no protected settings exist and loading completed cleanly.</summary>
    internal static JObject UnpersistedBackupSettings() {
      if (!loaded || recoveryRequired || StartupMessage != null) throw new InvalidOperationException("Settings recovery is required.");
      return ToBackupSettings(current);
    }

    /// <summary>Commits restored preferences and the encrypted script continuation in one transaction.</summary>
    internal static (SettingsModel Old, SettingsModel Next) CommitUnifiedRecovery(SettingsModel model,
      Action<System.Data.SQLite.SQLiteConnection, System.Data.SQLite.SQLiteTransaction> stage) {
      return Commit(model, RecoveryRequired, stage);
    }

    /// <summary>Gets the active model for runtime reads; callers must not mutate it.</summary>
    internal static SettingsModel Snapshot() { EnsureLoaded(); return current; }

    /// <summary>Checks user-editable fields before persistence.</summary>
    public static Dictionary<string, string> Validate(SettingsModel value) { return Validate(value, true); }

    /// <summary>Checks structural values and, for writes, live path availability.</summary>
    private static Dictionary<string, string> Validate(SettingsModel value, bool checkAvailability) {
      var errors = new Dictionary<string, string>();
      if (value == null) { errors[""] = "Settings are required."; return errors; }
      if (value.SchemaVersion != 1) errors["SchemaVersion"] = "Unsupported settings version.";
      if (value.Revision < 0 || value.Revision == long.MaxValue) errors["Revision"] = "Invalid revision.";
      if (value.Project == null) errors["Project"] = "Project settings are required.";
      if (value.Search == null || value.Search.Path == null || value.Search.PathRoot == null) errors["Search"] = "Search paths are required.";
      if (value.AutoCloseWindow == null || value.AutoCloseWindow.Title == null || value.AutoCloseWindow.ClassName == null || value.AutoCloseWindow.ProcessName == null) errors["AutoCloseWindow"] = "Window rules are required.";
      if (value.AutoCloseWindowLater == null || value.AutoCloseProcess == null || value.AutoCloseProcessLostFocus == null ||
          value.WithoutBackupPointProcess == null || value.Synonym == null || value.DefaultRegexp == null)
        errors["Lists"] = "Configuration lists are required.";
      if (!string.IsNullOrWhiteSpace(value.Locale) && !I18n.IsSupportedLocale(value.Locale))
        errors["Locale"] = "Select a supported locale: " + string.Join(", ", I18n.SupportedLocales) + ".";
      if (value.Theme != "system" && value.Theme != "dark" && value.Theme != "light") errors["Theme"] = "Select a supported theme.";
      CheckThemeColors(value.DarkColors, "DarkColors", errors);
      CheckThemeColors(value.LightColors, "LightColors", errors);
      if (value.Project != null) {
        CheckPath(value.Project.Nodejs, "Project.Nodejs", errors, checkAvailability);
        CheckPath(value.Project.Python, "Project.Python", errors, checkAvailability);
        CheckPath(value.Project.Note, "Project.Note", errors, checkAvailability);
        if (value.Project.Bat == null) errors["Project.Bat"] = "Select a folder or leave this empty.";
        if (value.Project.HexoNote == null) errors["Project.HexoNote"] = "Select a folder or leave this empty.";
        if (!string.IsNullOrWhiteSpace(value.Project.HexoNote) && ValidateOptionalPath(value.Project.HexoNote) == null) {
          CheckHexoBaseUrl(value.Project.HexoNoteLocalBaseUrl, "Project.HexoNoteLocalBaseUrl", errors);
          CheckHexoBaseUrl(value.Project.HexoNoteBaseUrl, "Project.HexoNoteBaseUrl", errors, false);
        }
      }
      if (value.EditerPath == null) errors["EditerPath"] = "Select a folder or leave this empty.";
      if (value.Search != null) {
        CheckList(value.Search.Path, "Search.Path", errors);
        CheckList(value.Search.PathRoot, "Search.PathRoot", errors);
      }
      if (value.AutoCloseWindow != null) {
        CheckList(value.AutoCloseWindow.Title, "AutoCloseWindow.Title", errors);
        CheckList(value.AutoCloseWindow.ClassName, "AutoCloseWindow.ClassName", errors);
        CheckList(value.AutoCloseWindow.ProcessName, "AutoCloseWindow.ProcessName", errors);
      }
      CheckList(value.AutoCloseWindowLater, "AutoCloseWindowLater", errors);
      CheckList(value.AutoCloseProcess, "AutoCloseProcess", errors);
      CheckList(value.AutoCloseProcessLostFocus, "AutoCloseProcessLostFocus", errors);
      CheckList(value.WithoutBackupPointProcess, "WithoutBackupPointProcess", errors);
      if (value.Synonym != null) for (var i = 0; i < value.Synonym.Count; i++) CheckList(value.Synonym[i], "Synonym[" + i + "]", errors);
      if (value.DefaultRegexp != null) foreach (var pair in value.DefaultRegexp) {
        if (string.IsNullOrWhiteSpace(pair.Key) || string.IsNullOrWhiteSpace(pair.Value)) errors["DefaultRegexp." + pair.Key] = "Enter a name and expression.";
        else try { _ = new Regex(pair.Value, RegexOptions.None, TimeSpan.FromMilliseconds(250)); }
          catch (ArgumentException) { errors["DefaultRegexp." + pair.Key] = "Invalid regular expression."; }
      }
      if (value.DefaultRegexp != null && value.DefaultRegexp.Keys.Select(key => key.Trim()).Distinct(StringComparer.Ordinal).Count() != value.DefaultRegexp.Count)
        errors["DefaultRegexp"] = "Expression names must be unique.";
      return errors.ToDictionary(pair => pair.Key, pair => Localize(pair.Value));
    }

    /// <summary>Translates local validation and startup status text.</summary>
    private static string Localize(string english) {
      if (english == null) return null;
      if (english.StartsWith("Select a supported locale: ", StringComparison.Ordinal))
        return Localize("Select a supported locale.") + " " + english.Substring("Select a supported locale: ".Length);
      var names = english.StartsWith("Legacy settings need review: ", StringComparison.Ordinal)
        ? english.Substring("Legacy settings need review: ".Length) : null;
      var key = names == null ? english : "Legacy settings need review:";
      string[] translated;
      switch (key) {
        case "Settings are required.": translated = new[] { "设置不能为空。", "設定不能為空。", "Se requiere la configuración.", "設定が必要です。", "Einstellungen sind erforderlich.", "Les paramètres sont requis.", "설정이 필요합니다." }; break;
        case "Unsupported settings version.": translated = new[] { "设置版本不受支持。", "設定版本不受支援。", "Versión no compatible.", "設定のバージョンに対応していません。", "Nicht unterstützte Version.", "Version non prise en charge.", "지원하지 않는 설정 버전입니다." }; break;
        case "Project settings are required.": translated = new[] { "应用目录设置不能为空。", "應用目錄設定不能為空。", "Se requieren las carpetas de aplicaciones.", "アプリのフォルダー設定が必要です。", "Projektordner sind erforderlich.", "Les dossiers des applications sont requis.", "애플리케이션 폴더 설정이 필요합니다." }; break;
        case "Search paths are required.": translated = new[] { "搜索目录不能为空。", "搜尋目錄不能為空。", "Se requieren las carpetas de búsqueda.", "検索フォルダーが必要です。", "Suchordner sind erforderlich.", "Les dossiers de recherche sont requis.", "검색 폴더가 필요합니다." }; break;
        case "Window rules are required.": translated = new[] { "窗口规则不能为空。", "視窗規則不能為空。", "Se requieren las reglas de ventanas.", "ウィンドウ規則が必要です。", "Fensterregeln sind erforderlich.", "Les règles de fenêtre sont requises.", "창 규칙이 필요합니다." }; break;
        case "Configuration lists are required.": translated = new[] { "设置列表不能为空。", "設定清單不能為空。", "Se requieren las listas.", "設定リストが必要です。", "Listen sind erforderlich.", "Les listes sont requises.", "설정 목록이 필요합니다." }; break;
        case "Invalid revision.": translated = new[] { "设置版本号无效。", "設定版本號無效。", "Revisión no válida.", "変更番号が無効です。", "Ungültige Revision.", "Révision non valide.", "설정 리비전이 잘못되었습니다." }; break;
        case "Select a supported locale.": translated = new[] { "请选择支持的语言。", "請選擇支援的語言。", "Seleccione un idioma compatible.", "対応言語を選択してください。", "Wählen Sie eine unterstützte Sprache.", "Choisissez une langue prise en charge.", "지원되는 언어를 선택하세요." }; break;
        case "Select a supported theme.": translated = new[] { "请选择有效的主题。", "請選擇有效的佈景主題。", "Seleccione un tema válido.", "テーマを選択してください。", "Wählen Sie ein gültiges Design.", "Choisissez un thème valide.", "지원되는 테마를 선택하세요." }; break;
        case "Theme colors are required.": translated = new[] { "主题颜色不能为空。", "佈景主題色彩不能為空。", "Se requieren colores del tema.", "テーマの色が必要です。", "Designfarben sind erforderlich.", "Les couleurs du thème sont requises.", "테마 색상이 필요합니다." }; break;
        case "Enter a six- or eight-digit hex color.": translated = new[] { "请输入 6 位或 8 位十六进制颜色。", "請輸入 6 位或 8 位十六進位色彩。", "Introduzca un color hexadecimal de seis u ocho dígitos.", "6 桁または 8 桁の 16 進数カラーを入力してください。", "Geben Sie einen sechs- oder achtstelligen Hexadezimalfarbwert ein.", "Saisissez une couleur hexadécimale à six ou huit chiffres.", "6자리 또는 8자리 16진수 색상 값을 입력하세요." }; break;
        case "Enter an HTTP or HTTPS base URL without credentials, query, or fragment.": translated = new[] { "请输入不含凭据、查询参数或片段的 HTTP/HTTPS 基础网址。", "請輸入不含憑證、查詢參數或片段的 HTTP/HTTPS 基礎網址。", "Introduzca una URL base HTTP o HTTPS sin credenciales, consulta ni fragmento.", "認証情報、クエリ、フラグメントを含まない HTTP/HTTPS のベース URL を入力してください。", "Geben Sie eine HTTP- oder HTTPS-Basis-URL ohne Anmeldedaten, Abfrage oder Fragment ein.", "Saisissez une URL de base HTTP ou HTTPS sans identifiants, requête ni fragment.", "자격 증명, 쿼리 또는 프래그먼트가 없는 HTTP 또는 HTTPS 기본 URL을 입력하세요." }; break;
        case "Enter a font.": translated = new[] { "请输入字体。", "請輸入字型。", "Introduzca una fuente.", "フォントを入力してください。", "Schrift eingeben.", "Indiquez une police.", "글꼴을 입력하세요." }; break;
        case "Enter a code font.": translated = new[] { "请输入代码字体。", "請輸入程式碼字型。", "Introduzca una fuente de código.", "コード用フォントを入力してください。", "Codeschrift eingeben.", "Indiquez une police de code.", "코드 글꼴을 입력하세요." }; break;
        case "Select a folder or leave this empty.": translated = new[] { "请选择目录或留空。", "請選擇目錄或留空。", "Seleccione una carpeta o deje el campo vacío.", "フォルダーを選ぶか空欄にしてください。", "Ordner wählen oder leer lassen.", "Choisissez un dossier ou laissez vide.", "폴더를 선택하거나 비워 두세요." }; break;
        case "Enter text or remove the row.": translated = new[] { "请输入内容或删除此行。", "請輸入內容或刪除此列。", "Introduzca texto o elimine la fila.", "入力するか行を削除してください。", "Text eingeben oder Zeile entfernen.", "Saisissez du texte ou supprimez la ligne.", "내용을 입력하거나 이 행을 삭제하세요." }; break;
        case "Enter a name and expression.": translated = new[] { "请输入名称和表达式。", "請輸入名稱和運算式。", "Introduzca un nombre y una expresión.", "名前と式を入力してください。", "Name und Ausdruck eingeben.", "Saisissez un nom et une expression.", "이름과 표현식을 입력하세요." }; break;
        case "Expression names must be unique.": translated = new[] { "表达式名称不能重复。", "運算式名稱不能重複。", "Los nombres deben ser únicos.", "名前は重複できません。", "Namen müssen eindeutig sein.", "Les noms doivent être uniques.", "표현식 이름은 중복될 수 없습니다." }; break;
        case "Selected folder is unavailable.": translated = new[] { "所选目录不可用。", "所選目錄無法使用。", "La carpeta seleccionada no está disponible.", "選択したフォルダーを利用できません。", "Der gewählte Ordner ist nicht verfügbar.", "Le dossier choisi est indisponible.", "선택한 폴더를 사용할 수 없습니다." }; break;
        case "Invalid regular expression.": translated = new[] { "正则表达式无效。", "規則運算式無效。", "Expresión regular no válida.", "正規表現が無効です。", "Ungültiger regulärer Ausdruck.", "Expression régulière non valide.", "정규식이 잘못되었습니다." }; break;
        case "Saved settings are unavailable. Defaults are active.": translated = new[] { "已保存设置不可用，当前使用默认设置。可在设置中重新保存。", "已儲存設定無法使用，目前使用預設設定。可在設定中重新儲存。", "La configuración guardada no está disponible. Se usan los valores predeterminados; puede volver a guardar.", "保存済みの設定を利用できません。既定値を使用しています。設定画面で保存し直せます。", "Gespeicherte Einstellungen sind nicht verfügbar. Standardwerte gelten; erneutes Speichern ist möglich.", "Les paramètres enregistrés sont indisponibles. Les valeurs par défaut sont actives; vous pouvez enregistrer à nouveau.", "저장된 설정을 사용할 수 없어 기본 설정을 사용합니다. 설정 화면에서 다시 저장할 수 있습니다." }; break;
        case "Saved settings are invalid. Defaults are active.": translated = new[] { "已保存设置损坏，当前使用默认设置。可在设置中重新保存。", "已儲存設定損毀，目前使用預設設定。可在設定中重新儲存。", "La configuración guardada no es válida. Se usan los valores predeterminados; puede volver a guardar.", "保存済みの設定が無効です。既定値を使用しています。設定画面で保存し直せます。", "Gespeicherte Einstellungen sind ungültig. Standardwerte gelten; erneutes Speichern ist möglich.", "Les paramètres enregistrés sont invalides. Les valeurs par défaut sont actives; vous pouvez enregistrer à nouveau.", "저장된 설정이 잘못되어 기본 설정을 사용합니다. 설정 화면에서 다시 저장할 수 있습니다." }; break;
        case "Legacy settings need review:": translated = new[] { "旧设置包含未知字段: ", "舊設定包含未知欄位: ", "La configuración anterior contiene campos desconocidos: ", "旧設定に不明な項目があります: ", "Alte Einstellungen enthalten unbekannte Felder: ", "Les anciens paramètres contiennent des champs inconnus : ", "이전 설정에 알 수 없는 필드가 있습니다: " }; break;
        case "Legacy settings need review.": translated = new[] { "旧设置需要检查。", "舊設定需要檢查。", "Revise la configuración anterior.", "旧設定を確認してください。", "Alte Einstellungen prüfen.", "Vérifiez les anciens paramètres.", "이전 설정을 확인하세요." }; break;
        case "Legacy settings are active but could not be migrated.": translated = new[] { "旧设置正在使用，但迁移失败。", "舊設定正在使用，但遷移失敗。", "Se usa la configuración anterior, pero no pudo migrarse.", "旧設定を使用中ですが移行できませんでした。", "Alte Einstellungen sind aktiv, konnten aber nicht migriert werden.", "Les anciens paramètres sont actifs, mais leur migration a échoué.", "이전 설정을 사용 중이지만 마이그레이션하지 못했습니다." }; break;
        case "Legacy settings could not be imported. Defaults are active.": translated = new[] { "旧设置无法导入，当前使用默认设置。", "舊設定無法匯入，目前使用預設設定。", "No se pudo importar la configuración anterior. Se usan los valores predeterminados.", "旧設定を読み込めません。既定値を使用しています。", "Alte Einstellungen konnten nicht importiert werden. Standardwerte gelten.", "Les anciens paramètres n’ont pas pu être importés. Les valeurs par défaut sont actives.", "이전 설정을 가져오지 못해 기본 설정을 사용합니다." }; break;
        case "Settings migrated, but the legacy file could not be removed.": translated = new[] { "设置已迁移，但旧文件无法删除。", "設定已遷移，但舊檔案無法刪除。", "La configuración se migró, pero no se pudo eliminar el archivo anterior.", "設定は移行しましたが旧ファイルを削除できません。", "Einstellungen wurden migriert, aber die alte Datei konnte nicht entfernt werden.", "Les paramètres ont été migrés, mais l’ancien fichier n’a pas pu être supprimé.", "설정을 마이그레이션했지만 이전 파일을 삭제하지 못했습니다." }; break;
        default: translated = null; break;
      }
      if (translated == null) return english;
      var locale = I18n.NormalizeLocale(current.Locale);
      var index = locale == "zh-CN" ? 0 : locale == "zh-TW" ? 1 : locale == "es" ? 2 : locale == "ja" ? 3 : locale == "de" ? 4 : locale == "fr" ? 5 : locale == "ko" ? 6 : -1;
      return index < 0 ? english : translated[index] + names;
    }

    /// <summary>Rejects unknown or malformed appearance overrides.</summary>
    private static void CheckThemeColors(Dictionary<string, string> colors, string section, Dictionary<string, string> errors) {
      if (colors == null) { errors[section] = "Theme colors are required."; return; }
      foreach (var color in colors)
        if ((!ThemeManager.EditableColorKeys.Contains(color.Key) && !ThemeManager.LegacyColorKeys.Contains(color.Key)) ||
            !Regex.IsMatch(color.Value ?? "", @"^#(?:[0-9A-Fa-f]{6}|[0-9A-Fa-f]{8})$"))
          errors[section + "." + color.Key] = "Enter a six- or eight-digit hex color.";
    }

    /// <summary>Accepts only bounded web base URLs suitable for opening a note path.</summary>
    private static void CheckHexoBaseUrl(string value, string key, Dictionary<string, string> errors, bool required = true) {
      if (!required && string.IsNullOrWhiteSpace(value)) return;
      if (string.IsNullOrWhiteSpace(value) || value.Length > 2048 ||
          !Uri.TryCreate(value, UriKind.Absolute, out var url) ||
          (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps) ||
          !string.IsNullOrEmpty(url.UserInfo) || !string.IsNullOrEmpty(url.Query) || !string.IsNullOrEmpty(url.Fragment))
        errors[key] = "Enter an HTTP or HTTPS base URL without credentials, query, or fragment.";
    }

    /// <summary>Checks ordered entries without collapsing their indices.</summary>
    private static void CheckList(List<string> values, string key, Dictionary<string, string> errors) {
      if (values == null) { errors[key] = "Enter text or remove the row."; return; }
      for (var i = 0; i < values.Count; i++) {
        var itemKey = key + "[" + i + "]";
        if (string.IsNullOrWhiteSpace(values[i])) errors[itemKey] = "Enter text or remove the row.";
      }
    }

    /// <summary>Applies the same local-directory rule used when saving settings to one editor row.</summary>
    internal static string ValidateDirectoryRow(string value) {
      if (string.IsNullOrWhiteSpace(value)) return null;
      var errors = new Dictionary<string, string>();
      CheckPath(value, "row", errors, true);
      return errors.TryGetValue("row", out var error) ? Localize(error) : null;
    }

    /// <summary>Returns a nonblocking warning for an optional file or directory path.</summary>
    internal static string ValidateOptionalPath(string value, bool file = false) {
      if (string.IsNullOrWhiteSpace(value)) return null;
      var errors = new Dictionary<string, string>();
      CheckPath(value, "path", errors, true, file);
      return errors.TryGetValue("path", out var warning) ? Localize(warning) : null;
    }

    /// <summary>Stages local replacements for missing imported folders; the caller must confirm before saving.</summary>
    internal static Dictionary<string, string> RemapUnavailablePortablePaths(SettingsModel imported, SettingsModel local) {
      var replaced = new Dictionary<string, string>();
      var errors = Validate(imported);
      foreach (var name in new[] { "Nodejs", "Python", "Note" }) {
        var key = "Project." + name;
        if (!errors.ContainsKey(key)) continue;
        var property = typeof(ProjectSettings).GetProperty(name);
        replaced.Add(key, (string)property.GetValue(imported.Project));
        var fallback = (string)property.GetValue(local.Project);
        property.SetValue(imported.Project, ValidateOptionalPath(fallback) == null ? fallback ?? "" : "");
      }
      return replaced;
    }

    /// <summary>Accepts only local absolute picker paths and rechecks selected targets on save.</summary>
    private static void CheckPath(string value, string key, Dictionary<string, string> errors, bool checkAvailability, bool file = false) {
      if (value == null) { errors[key] = "Select a folder or leave this empty."; return; }
      if (value.Length == 0) return;
      try {
        var path = value.Trim();
        if (!Regex.IsMatch(path, @"^[A-Za-z]:[\\/](?![\\/])") || path.IndexOf('%') >= 0)
          { errors[key] = "Selected folder is unavailable."; return; }
        var full = Path.GetFullPath(path);
        if (file && (!string.Equals(Path.GetExtension(full), ".exe", StringComparison.OrdinalIgnoreCase) ||
            path.IndexOf('"') >= 0 || path.IndexOf('\r') >= 0 || path.IndexOf('\n') >= 0)) {
          errors[key] = "Selected folder is unavailable.";
          return;
        }
        if (checkAvailability && !(file ? File.Exists(full) : Directory.Exists(full)))
          errors[key] = "Selected folder is unavailable.";
      } catch (Exception error) when (error is ArgumentException || error is IOException || error is NotSupportedException || error is UnauthorizedAccessException) {
        errors[key] = "Selected folder is unavailable.";
      }
    }

    /// <summary>Trims editor text while preserving regex pattern spacing.</summary>
    private static void Normalize(SettingsModel value) {
      value.Locale = value.Locale?.Trim() ?? "";
      value.Font = string.Join(", ", (value.Font ?? "").Split(',').Select(part => part.Trim()).Where(part => part.Length != 0));
      value.CodeFont = string.Join(", ", (value.CodeFont ?? "").Split(',').Select(part => part.Trim()).Where(part => part.Length != 0));
      value.Project.Nodejs = value.Project.Nodejs.Trim(); value.Project.Python = value.Project.Python.Trim();
      value.Project.Bat = value.Project.Bat.Trim(); value.Project.HexoNote = value.Project.HexoNote.Trim();
      value.Project.HexoNoteBaseUrl = value.Project.HexoNoteBaseUrl?.Trim();
      value.Project.HexoNoteLocalBaseUrl = value.Project.HexoNoteLocalBaseUrl?.Trim();
      value.Project.Note = value.Project.Note.Trim(); value.EditerPath = value.EditerPath?.Trim() ?? "";
      foreach (var list in new[] { value.Search.Path, value.Search.PathRoot, value.AutoCloseWindow.Title,
        value.AutoCloseWindow.ClassName, value.AutoCloseWindow.ProcessName, value.AutoCloseWindowLater,
        value.AutoCloseProcess, value.AutoCloseProcessLostFocus, value.WithoutBackupPointProcess })
        for (var i = 0; i < list.Count; i++) list[i] = list[i].Trim();
      foreach (var list in new[] { value.AutoCloseWindow.ProcessName, value.AutoCloseProcess,
        value.AutoCloseProcessLostFocus, value.WithoutBackupPointProcess })
        for (var i = 0; i < list.Count; i++) list[i] = NormalizeProcessName(list[i]);
      foreach (var group in value.Synonym) for (var i = 0; i < group.Count; i++) group[i] = group[i].Trim();
      value.DefaultRegexp = value.DefaultRegexp.ToDictionary(pair => pair.Key.Trim(), pair => pair.Value);
    }

    /// <summary>Removes an optional executable suffix from a process name.</summary>
    internal static string NormalizeProcessName(string name) {
      var trimmed = name?.Trim() ?? "";
      return trimmed.Length > 4 && trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
        ? trimmed.Substring(0, trimmed.Length - 4) : trimmed;
    }

    /// <summary>Commits one revision, then activates and reloads affected subsystems.</summary>
    public static List<string> Save(SettingsModel value, bool allowReconfiguration = false) {
      var saved = Commit(value, allowReconfiguration);
      return Settings.Activate(saved.Old, saved.Next);
    }

    /// <summary>Commits a detached draft off the UI thread; the caller must activate the result on its UI dispatcher.</summary>
    internal static Task<(SettingsModel Old, SettingsModel Next)> CommitAsync(SettingsModel value,
      Action<string, long, string> measured = null, bool allowReconfiguration = false) {
      var detached = value.Clone();
      if (measured == null) return Task.Factory.StartNew(() => Commit(detached, allowReconfiguration), CancellationToken.None,
        TaskCreationOptions.LongRunning, TaskScheduler.Default);
      var queued = Stopwatch.GetTimestamp();
      return Task.Factory.StartNew(() => {
        var previous = commitMeasured;
        var thread = Thread.CurrentThread.ManagedThreadId;
        var points = 0;
        commitMeasured = (phase, elapsed, status) => {
          if (phase == "worker-total" || ++points <= 95) measured(phase, elapsed, status);
        };
        Action<string, long, long> coreMeasured = (phase, elapsed, success) => {
          if (Thread.CurrentThread.ManagedThreadId == thread && phase.StartsWith("core-", StringComparison.Ordinal) &&
              (phase.EndsWith("-ProtectedData", StringComparison.Ordinal) || phase.EndsWith("-LicenseSession", StringComparison.Ordinal)))
            CommitMeasurement(phase, elapsed, success == 0 ? "failed" : "ok");
        };
        CoreClient.PerformanceMeasured += coreMeasured;
        try {
          CommitPoint("worker-queue", queued);
          return MeasureCommit("worker-total", () => Commit(detached, allowReconfiguration));
        } finally {
          CoreClient.PerformanceMeasured -= coreMeasured;
          commitMeasured = previous;
        }
      }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    /// <summary>Reports only fixed phase names and durations without affecting the protected transaction.</summary>
    private static void CommitMeasurement(string phase, long elapsed, string status) {
      try { commitMeasured?.Invoke(phase, Math.Max(0, elapsed), status); }
      catch { }
    }

    /// <summary>Records a completed wait and returns a monotonic timestamp for the next phase.</summary>
    internal static long CommitPoint(string phase, long started) {
      var now = Stopwatch.GetTimestamp();
      CommitMeasurement(phase, (now - started) * 1000 / Stopwatch.Frequency, "ok");
      return now;
    }

    /// <summary>Measures one protected-save operation, retaining its original return value and failure.</summary>
    internal static T MeasureCommit<T>(string phase, Func<T> operation) {
      if (commitMeasured == null) return operation();
      var started = Stopwatch.GetTimestamp();
      var status = "failed";
      try {
        var value = operation();
        status = "ok";
        return value;
      } finally { CommitMeasurement(phase, (Stopwatch.GetTimestamp() - started) * 1000 / Stopwatch.Frequency, status); }
    }

    /// <summary>Measures a void protected-save operation without changing its exception handling.</summary>
    internal static void MeasureCommit(string phase, Action operation) {
      MeasureCommit(phase, () => { operation(); return true; });
    }

    /// <summary>Preserves revision checks and the complete protected transaction before exposing the new snapshot.</summary>
    private static (SettingsModel Old, SettingsModel Next) Commit(SettingsModel value, bool allowReconfiguration = false,
      Action<System.Data.SQLite.SQLiteConnection, System.Data.SQLite.SQLiteTransaction> stage = null) {
      var errors = MeasureCommit("draft-validation", () => Validate(value));
      if (errors.Count != 0) throw new ArgumentException(string.Join(", ", errors.Keys));
      SettingsModel old, next;
      var started = Stopwatch.GetTimestamp();
      lock (Sync) {
        CommitPoint("settings-lock", started);
        MeasureCommit("settings-loaded", EnsureLoaded);
        if (recoveryRequired && !allowReconfiguration) throw new InvalidOperationException("Settings recovery is required.");
        if (value.Revision != current.Revision) throw new InvalidOperationException("Settings changed; reload the editor.");
        old = current;
        next = value.Clone();
        PreserveHexoRecovery(next.Project, current.Project);
        if (current.EnableRest && !next.EnableRest && TaskThread.IsResting)
          throw new InvalidOperationException("Wait until the current rest ends before turning it off.");
        Normalize(next);
        PreserveHexoRecovery(next.Project, current.Project);
        errors = MeasureCommit("normalized-validation", () => Validate(next));
        if (errors.Count != 0) throw new ArgumentException(string.Join(", ", errors.Keys));
        JapaneseSearchManager.RequireReady(next.Locale);
        next.Revision++;
        MeasureCommit("protected-write", () => WriteSettingsEnvelope(next, allowReconfiguration, stage));
        current = next;
        recoveryRequired = false;
        StartupMessage = null;
        if (old.Locale != next.Locale) JapaneseSearchManager.PublishLocaleHint(next.Locale);
      }
      return (old, next);
    }

    /// <summary>Retains machine-local recovery data across ordinary save, reset and import.</summary>
    internal static void PreserveHexoRecovery(ProjectSettings next, ProjectSettings retained) {
      next.HexoContentSourceAdopted = retained.HexoContentSourceAdopted;
      if (!retained.HexoContentSourceAdopted) return;
      next.HexoNote = retained.HexoNote;
      next.HexoNoteLocalBaseUrl = retained.HexoNoteLocalBaseUrl;
      next.HexoNoteBaseUrl = retained.HexoNoteBaseUrl;
    }

    /// <summary>Records successful legacy-source handoff without overwriting an open editor's draft.</summary>
    internal static void RecordHexoContentSourceAdopted() {
      var newlyAdopted = false;
      lock (Sync) {
        EnsureLoaded();
        // Automatic lifecycle bookkeeping must not trigger explicit settings recovery.
        if (StartupMessage != null) throw new InvalidOperationException("Settings require review before recording Hexo takeover.");
        var next = current;
        if (!current.Project.HexoContentSourceAdopted) {
          next = current.Clone();
          next.Project.HexoContentSourceAdopted = true;
          newlyAdopted = true;
          next.Revision++;
          WriteSettingsEnvelope(next);
          // A readback failure must not let a later ordinary Save overwrite the committed receipt.
          current = next;
        }
        byte[] persisted = null;
        try {
          persisted = ProtectedSettingsStore.Read();
          var readback = persisted == null ? null : JObject.Parse(Encoding.UTF8.GetString(persisted));
          if ((bool?)readback?["Project"]?["HexoContentSourceAdopted"] != true || (long?)readback?["Revision"] != next.Revision)
            throw new InvalidDataException("Hexo takeover receipt could not be verified.");
        } finally { if (persisted != null) Array.Clear(persisted, 0, persisted.Length); }
        current = next;
      }
      // A presentation callback cannot invalidate the already verified protected receipt.
      if (newlyAdopted) { try { HexoContentSourceAdopted?.Invoke(); } catch (Exception error) { Log.Error(error); } }
    }

    private static void WriteSettingsEnvelope(SettingsModel value, bool allowReconfiguration = false,
      Action<System.Data.SQLite.SQLiteConnection, System.Data.SQLite.SQLiteTransaction> stage = null) {
      var plain = MeasureCommit("serialize", () => Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(value)));
      try { ProtectedSettingsStore.Write(plain, stage, allowReconfiguration); }
      finally { Array.Clear(plain, 0, plain.Length); }
    }

    /// <summary>Reads existing uninstall settings without importing YAML, activating features or creating protection state.</summary>
    internal static SettingsModel ReadForUninstall() {
      var plain = ProtectedSettingsStore.ReadNormalDatabase();
      try {
        if (plain == null) return null;
        var json = JObject.Parse(Encoding.UTF8.GetString(plain));
        NormalizeStoredJson(json);
        RequireJsonShape(json);
        var model = json.ToObject<SettingsModel>(JsonSerializer.Create(
          new JsonSerializerSettings { MissingMemberHandling = MissingMemberHandling.Error }));
        if (Validate(model, false).Count != 0) throw new InvalidDataException("UninstallSettingsUnavailable");
        return model;
      } finally { if (plain != null) Array.Clear(plain, 0, plain.Length); }
    }

    /// <summary>Resets ordinary preferences while atomically retaining licensing, vault custody and content recovery.</summary>
    internal static void ResetForUninstall(SettingsModel expected) {
      if (expected == null) return;
      var next = SettingsModel.CreateDefaults();
      PreserveHexoRecovery(next.Project, expected.Project);
      next.Revision = checked(expected.Revision + 1);
      if (Validate(next, false).Count != 0) throw new InvalidDataException("UninstallSettingsUnavailable");
      var plain = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(next));
      try {
        ProtectedSettingsStore.Write(plain, (db, transaction) => {
          var retained = ProtectedSettingsStore.ReadTransaction(db, transaction);
          try {
            if (retained == null) throw new InvalidDataException("UninstallSettingsChanged");
            var json = JObject.Parse(Encoding.UTF8.GetString(retained));
            NormalizeStoredJson(json);
            if (!JToken.DeepEquals(json, JObject.FromObject(expected)))
              throw new InvalidDataException("UninstallSettingsChanged");
          } finally { if (retained != null) Array.Clear(retained, 0, retained.Length); }
          var recovery = HexoRollbackJournal.Read(db, transaction);
          if (recovery != null && !recovery.Complete) throw new InvalidDataException("UninstallRecoveryPending");
        });
      } finally { Array.Clear(plain, 0, plain.Length); }
    }

    private static void NormalizeHexoAdoption(JObject json) {
      if (json["Project"] is JObject project && project["HexoContentSourceAdopted"] == null)
        project["HexoContentSourceAdopted"] = false;
    }

    /// <summary>Loads the local envelope or imports the legacy YAML once.</summary>
    internal static void EnsureLoaded() {
      if (loaded) return;
      lock (Sync) {
        if (loaded) return;
        byte[] bytes;
        try { bytes = ProtectedSettingsStore.Read(); }
        catch (Exception) { recoveryRequired = true; StartupMessage = "Saved settings are unavailable. Defaults are active."; loaded = true; return; }
        if (bytes != null) {
          try {
            var json = JObject.Parse(Encoding.UTF8.GetString(bytes));
            NormalizeStoredJson(json);
            var model = json.ToObject<SettingsModel>(JsonSerializer.Create(new JsonSerializerSettings { MissingMemberHandling = MissingMemberHandling.Error }));
            if (model != null && !string.IsNullOrWhiteSpace(model.Locale) && !I18n.IsSupportedLocale(model.Locale)) {
              StartupMessage = "Unsupported locale " + model.Locale + ". Supported: " + string.Join(", ", I18n.SupportedLocales) + ". English is active.";
              model.Locale = "en";
            }
            if (Validate(model, false).Count != 0) throw new InvalidDataException();
            current = model;
          } catch (Exception) { recoveryRequired = true; StartupMessage = "Saved settings are invalid. Defaults are active."; }
          finally { Array.Clear(bytes, 0, bytes.Length); }
          loaded = true;
          return;
        }
        if (File.Exists(App.configFile)) {
          try {
            var legacy = ImportLegacy(App.configFile);
            current = legacy;
            if (UnknownLegacyKeys.Count == 0 && Validate(legacy, false).Count == 0) try {
              var plain = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(legacy));
              try { ProtectedSettingsStore.Write(plain); }
              finally { Array.Clear(plain, 0, plain.Length); }
              pendingLegacyDelete = true;
            } catch (Exception) { StartupMessage = "Legacy settings are active but could not be migrated."; }
            else StartupMessage = UnknownLegacyKeys.Count == 0 ? "Legacy settings need review." :
              "Legacy settings need review: " + string.Join(", ", UnknownLegacyKeys);
          } catch (Exception) { StartupMessage = "Legacy settings could not be imported. Defaults are active."; }
        }
        loaded = true;
      }
    }

    /// <summary>Retires the legacy file after the committed model has been activated.</summary>
    internal static void CompleteStartupActivation() {
      if (!pendingLegacyDelete) return;
      try { File.Delete(App.configFile); pendingLegacyDelete = false; }
      catch { StartupMessage = "Settings migrated, but the legacy file could not be removed."; }
    }

    /// <summary>Imports the known legacy YAML keys and rejects unknown settings.</summary>
    private static SettingsModel ImportLegacy(string path) {
      UnknownLegacyKeys.Clear();
      var yaml = new YamlStream();
      using (var reader = File.OpenText(path)) yaml.Load(reader);
      if (yaml.Documents.Count != 1 || !(yaml.Documents[0].RootNode is YamlMappingNode)) throw new InvalidDataException();
      var root = (YamlMappingNode)yaml.Documents[0].RootNode;
      var model = SettingsModel.CreateDefaults();
      var known = new HashSet<string> { "locale", "theme", "font", "codeFont", "project", "search", "autoCloseWindow",
        "autoCloseWindowLater", "autoCloseProcess", "autoCloseProcessLostFocus", "withoutBackupPointProcess", "keyWords",
        "synonym", "defaultRegexp", "enableCtrlSpace", "isAutoRun", "isQuiet", "isLShiftFForIn", "editerPath", "toWindowMapping" };
      CheckKeys(root, known);
      model.Locale = Scalar(root, "locale", model.Locale);
      model.Theme = Scalar(root, "theme", model.Theme);
      model.Font = Scalar(root, "font", model.Font);
      model.CodeFont = Scalar(root, "codeFont", model.CodeFont);
      model.EnableCtrlSpace = Boolean(root, "enableCtrlSpace", model.EnableCtrlSpace);
      model.IsAutoRun = Boolean(root, "isAutoRun", model.IsAutoRun);
      model.IsQuiet = Boolean(root, "isQuiet", false);
      model.EditerPath = Scalar(root, "editerPath", "");
      var project = Map(root, "project", "nodejs", "python", "bat", "hexoNote", "note");
      if (project != null) {
        model.Project.Nodejs = Scalar(project, "nodejs", ""); model.Project.Python = Scalar(project, "python", "");
        model.Project.Bat = Scalar(project, "bat", ""); model.Project.HexoNote = Scalar(project, "hexoNote", "");
        model.Project.Note = Scalar(project, "note", model.Project.Note);
      }
      var search = Map(root, "search", "path", "pathRoot");
      if (search != null) { model.Search.Path = List(search, "path"); model.Search.PathRoot = List(search, "pathRoot"); }
      // Accept the removed legacy flag without restoring its behavior.
      var close = Map(root, "autoCloseWindow", "isAllBottomRight", "title", "className", "processName");
      if (close != null) {
        model.AutoCloseWindow.Title = List(close, "title"); model.AutoCloseWindow.ClassName = List(close, "className");
        model.AutoCloseWindow.ProcessName = List(close, "processName");
      }
      model.AutoCloseWindowLater = List(root, "autoCloseWindowLater");
      model.AutoCloseProcess = List(root, "autoCloseProcess");
      model.AutoCloseProcessLostFocus = List(root, "autoCloseProcessLostFocus");
      model.WithoutBackupPointProcess = List(root, "withoutBackupPointProcess");
      YamlNode node;
      if (root.Children.TryGetValue(new YamlScalarNode("synonym"), out node)) {
        var groups = node as YamlSequenceNode ?? throw new InvalidDataException();
        model.Synonym = groups.Children.Select(group => ((YamlSequenceNode)group).Children.Select(item => ((YamlScalarNode)item).Value).ToList()).ToList();
      }
      var regex = Map(root, "defaultRegexp");
      if (regex != null) foreach (var pair in regex.Children) model.DefaultRegexp.Add(((YamlScalarNode)pair.Key).Value, ((YamlScalarNode)pair.Value).Value);
      if (Validate(model, false).Count != 0) StartupMessage = "Legacy settings need review.";
      return model;
    }

    /// <summary>Migrates known persisted fields and validates their shape for every stored-settings reader.</summary>
    internal static void NormalizeStoredJson(JObject json) {
      json.Remove("IsLShiftFForIn");
      json.Remove("KeyWords");
      NormalizeSettingsDefaults(json);
      RequireJsonShape(json);
    }

    /// <summary>Applies known backward-compatible defaults before strict shape validation.</summary>
    private static void NormalizeSettingsDefaults(JObject json) {
      if (json["DarkColors"] == null) json["DarkColors"] = new JObject();
      if (json["LightColors"] == null) json["LightColors"] = new JObject();
      if (json["AutoHideTaskbar"] == null) json["AutoHideTaskbar"] = false;
      if (json["EnableRest"] == null) json["EnableRest"] = false;
      if (json["EnableFJShortcuts"] == null) json["EnableFJShortcuts"] = true;
      if (json["EnableShiftTapShortcuts"] == null) json["EnableShiftTapShortcuts"] = false;
      if (json["EnableShiftF13Shortcuts"] == null) json["EnableShiftF13Shortcuts"] = true;
      if (json["Project"] is JObject project) {
        if (project["HexoNoteBaseUrl"] == null) project["HexoNoteBaseUrl"] = ProjectSettings.DefaultHexoNoteBaseUrl;
        if (project["HexoNoteLocalBaseUrl"] == null) project["HexoNoteLocalBaseUrl"] = ProjectSettings.DefaultHexoNoteLocalBaseUrl;
      }
      NormalizeHexoAdoption(json);
    }

    /// <summary>Rejects missing or unexpected fields in a stored envelope.</summary>
    private static void RequireJsonShape(JObject json) {
      var required = new[] { "SchemaVersion", "Revision", "Locale", "Theme", "DarkColors", "LightColors", "Font", "CodeFont", "Project", "Search",
        "AutoCloseWindow", "AutoCloseWindowLater", "AutoCloseProcess", "AutoCloseProcessLostFocus", "WithoutBackupPointProcess",
        "Synonym", "DefaultRegexp", "EnableCtrlSpace", "EnableFJShortcuts", "EnableShiftTapShortcuts", "EnableShiftF13Shortcuts",
        "IsAutoRun", "AutoHideTaskbar", "EnableRest", "IsQuiet", "EditerPath" };
      if (json.Properties().Count() != required.Length || required.Any(name => json[name] == null)) throw new InvalidDataException();
      RequireObject((JObject)json["Project"], "Nodejs", "Python", "Bat", "HexoNote", "HexoNoteLocalBaseUrl", "HexoNoteBaseUrl", "HexoContentSourceAdopted", "Note");
      RequireObject((JObject)json["Search"], "Path", "PathRoot");
      var close = (JObject)json["AutoCloseWindow"];
      close?.Property("IsAllBottomRight")?.Remove();
      RequireObject(close, "Title", "ClassName", "ProcessName");
    }

    /// <summary>Checks a required nested JSON object.</summary>
    private static void RequireObject(JObject value, params string[] names) {
      if (value == null || value.Properties().Count() != names.Length || names.Any(name => value[name] == null)) throw new InvalidDataException();
    }

    /// <summary>Records legacy field names that require manual review.</summary>
    private static void CheckKeys(YamlMappingNode map, IEnumerable<string> keys) {
      var allowed = new HashSet<string>(keys);
      foreach (var pair in map.Children) if (!(pair.Key is YamlScalarNode) || !allowed.Contains(((YamlScalarNode)pair.Key).Value))
        UnknownLegacyKeys.Add((pair.Key as YamlScalarNode)?.Value ?? "<invalid key>");
    }

    /// <summary>Reads one optional legacy mapping.</summary>
    private static YamlMappingNode Map(YamlMappingNode parent, string key, params string[] keys) {
      YamlNode node;
      if (!parent.Children.TryGetValue(new YamlScalarNode(key), out node)) return null;
      var map = node as YamlMappingNode ?? throw new InvalidDataException();
      if (keys.Length != 0) CheckKeys(map, keys);
      return map;
    }

    /// <summary>Reads one optional legacy scalar.</summary>
    private static string Scalar(YamlMappingNode parent, string key, string fallback) {
      YamlNode node;
      if (!parent.Children.TryGetValue(new YamlScalarNode(key), out node)) return fallback;
      return (node as YamlScalarNode)?.Value ?? throw new InvalidDataException();
    }

    /// <summary>Reads one optional legacy Boolean.</summary>
    private static bool Boolean(YamlMappingNode parent, string key, bool fallback) {
      var value = Scalar(parent, key, null);
      if (value == null) return fallback;
      bool result;
      if (!bool.TryParse(value, out result)) throw new InvalidDataException();
      return result;
    }

    /// <summary>Reads one optional legacy sequence.</summary>
    private static List<string> List(YamlMappingNode parent, string key) {
      YamlNode node;
      if (!parent.Children.TryGetValue(new YamlScalarNode(key), out node)) return new List<string>();
      if (node is YamlScalarNode && string.IsNullOrEmpty(((YamlScalarNode)node).Value)) return new List<string>();
      var list = node as YamlSequenceNode ?? throw new InvalidDataException();
      return list.Children.Select(item => (item as YamlScalarNode)?.Value ?? throw new InvalidDataException()).ToList();
    }
  }
}
