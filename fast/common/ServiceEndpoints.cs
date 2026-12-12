using System;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace fast {
  /// <summary>Shows only bound endpoints reported by the current admitted service session.</summary>
  internal static class ServiceEndpoints {
    internal static volatile int HostPort;
    private static volatile bool hostPortInUse;
    internal static event Action HostPortInUseChanged;
    internal static bool HostPortInUse {
      get => hostPortInUse;
      set {
        if (hostPortInUse == value) return;
        hostPortInUse = value;
        HostPortInUseChanged?.Invoke();
      }
    }
    internal const string StatusTag = "fast-service-status";
    private static readonly I18nText Pending = new I18nText("not ready", "未就绪", "未就緒", "no disponible", "未準備", "nicht bereit", "non prêt", ko: "준비되지 않음");
    private static readonly I18nText Listening = new I18nText("listening", "监听中", "監聽中", "en escucha", "待受中", "aktiv", "en écoute", ko: "수신 대기 중");
    private static readonly I18nText Conflict = new I18nText("using alternate port", "使用备用端口", "使用備用連接埠", "usando puerto alternativo", "代替ポートを使用中", "Alternativer Port wird verwendet", "port alternatif utilisé", ko: "대체 포트 사용 중");
    private static readonly I18nText Title = new I18nText("Service ports (TCP)", "服务端口（TCP）", "服務連接埠（TCP）", "Puertos de servicio (TCP)", "サービスのポート (TCP)", "Dienstports (TCP)", "Ports de service (TCP)", ko: "서비스 포트 (TCP)");
    private static readonly I18nText Purpose = new I18nText("Purpose", "用途", "用途", "Uso", "用途", "Zweck", "Usage", ko: "용도");
    private static readonly I18nText Ports = new I18nText("Default → actual", "默认 → 实际", "預設 → 實際", "Pred. → real", "既定 → 実際", "Standard → aktuell", "Défaut → actuel", ko: "기본 → 실제");
    private static readonly I18nText Status = new I18nText("Status", "状态", "狀態", "Estado", "状態", "Status", "État", ko: "상태");
    private static readonly I18nText Api = new I18nText("Node HTTP API", "Node HTTP API（用户接口）", "Node HTTP API（使用者介面）", "API HTTP de Node", "Node HTTP API", "Node HTTP API", "API HTTP Node", ko: "Node HTTP API");
    private static readonly I18nText HostRpc = new I18nText("Host RPC (internal)", "Host RPC（内部通信）", "Host RPC（內部通訊）", "RPC Host (interno)", "Host RPC（内部通信）", "Host RPC (intern)", "RPC Host (interne)", ko: "Host RPC (내부 통신)");
    private static readonly I18nText NodeRpc = new I18nText("Node RPC (internal)", "Node RPC（内部通信）", "Node RPC（內部通訊）", "RPC Node (interno)", "Node RPC（内部通信）", "Node RPC (intern)", "RPC Node (interne)", ko: "Node RPC (내부 통신)");
    private static readonly I18nText Bridge = new I18nText("Editor/browser WS", "编辑器／浏览器 WS", "編輯器／瀏覽器 WS", "WS editor/navegador", "エディター／ブラウザー WS", "Editor/Browser WS", "WS éditeur/navigateur", ko: "편집기/브라우저 WS");
    private static readonly I18nText InternalReady = new I18nText("Current port: {0}.\nThe internal connection is established. No action needed.", "当前端口：{0}。\n内部连接已建立，无需处理。", "目前連接埠：{0}。\n內部連線已建立，無需處理。", "Puerto actual: {0}.\nConexión interna establecida. No requiere acción.", "現在のポート：{0}。\n内部接続が確立しました。操作は不要です。", "Aktueller Port: {0}.\nInterne Verbindung steht. Kein Eingriff nötig.", "Port actuel : {0}.\nConnexion interne établie. Aucune action requise.", ko: "현재 포트: {0}.\n내부 연결이 설정되었습니다. 조치가 필요하지 않습니다.");
    private static readonly I18nText InternalPending = new I18nText("Reported port: {0}; awaiting connection confirmation.\nCheck that Host and Node started successfully.", "报告端口：{0}，尚待连接确认。\n请检查主程序和 Node 服务是否启动成功。", "回報連接埠：{0}，尚待連線確認。\n請檢查主程式和 Node 服務是否啟動成功。", "Puerto informado: {0}; conexión pendiente.\nCompruebe el inicio de Host y Node.", "報告ポート：{0}。接続は未確認です。\nHost と Node の起動を確認してください。", "Gemeldeter Port: {0}; Verbindung noch unbestätigt.\nStart von Host und Node prüfen.", "Port signalé : {0}; connexion à confirmer.\nVérifiez le démarrage de Host et Node.", ko: "보고된 포트: {0}. 연결 확인을 기다리고 있습니다.\nHost와 Node가 정상적으로 시작되었는지 확인하세요.");
    private static readonly I18nText ApiAdvice = new I18nText("Update custom API callers to:\nhttp://127.0.0.1:{0}\nThe program opens configuration at the correct address.", "请将自定义 API 调用地址更新为：\nhttp://127.0.0.1:{0}\n配置页面由程序打开正确地址。", "請將自訂 API 呼叫位址更新為：\nhttp://127.0.0.1:{0}\n設定頁面由程式開啟正確位址。", "Actualice la API a:\nhttp://127.0.0.1:{0}\nEl programa abre la configuración correcta.", "API 呼び出し先を次のアドレスに更新してください：\nhttp://127.0.0.1:{0}\n設定画面は正しいアドレスで開きます。", "Eigene API-Aufrufe auf folgende Adresse ändern:\nhttp://127.0.0.1:{0}\nDie Konfiguration öffnet das Programm korrekt.", "Mettez l’API à jour vers :\nhttp://127.0.0.1:{0}\nLe programme ouvre la configuration à la bonne adresse.", ko: "사용자 지정 API 호출 주소를 다음으로 변경하세요:\nhttp://127.0.0.1:{0}\n프로그램은 올바른 주소로 설정 페이지를 엽니다.");
    private static readonly I18nText BridgeAdvice = new I18nText("Set the browser/editor extension port to {0}.\nTo return to the default port {1},\nfirst check its availability, then restart the service.", "请将浏览器／编辑器插件端口改为 {0}。\n如需恢复默认端口 {1}，\n请先确认该端口是否可用，再重启服务。", "請將瀏覽器／編輯器外掛連接埠改為 {0}。\n如需恢復預設連接埠 {1}，\n請先確認該連接埠是否可用，再重新啟動服務。", "Cambie el puerto del navegador/editor a {0}.\nPara volver al puerto predeterminado {1},\ncompruebe su disponibilidad y reinicie el servicio.", "拡張機能のポートを {0} に変更してください。\n既定のポート {1} に戻す場合は、\n利用可能か確認してからサービスを再起動してください。", "Browser-/Editor-Port auf {0} ändern.\nZur Rückkehr zum Standardport {1}\nzuerst Verfügbarkeit prüfen, dann Dienst neu starten.", "Réglez le port du navigateur/éditeur sur {0}.\nPour revenir au port par défaut {1},\nvérifiez sa disponibilité, puis redémarrez le service.", ko: "브라우저/편집기 확장 프로그램의 포트를 {0}(으)로 설정하세요.\n기본 포트 {1}(으)로 돌아가려면\n먼저 해당 포트를 사용할 수 있는지 확인한 후 서비스를 다시 시작하세요.");
    private static readonly I18nText PendingAdvice = new I18nText("Not ready. Check whether this service started successfully.\nInspect its startup error.", "尚未就绪，请检查该服务是否启动成功。\n如有启动错误，请查看错误详情。", "尚未就緒，請檢查該服務是否啟動成功。\n如有啟動錯誤，請查看錯誤詳情。", "No disponible. Compruebe el inicio del servicio\ny su error de arranque.", "未準備です。サービスの起動結果と\n起動エラーを確認してください。", "Noch nicht bereit. Dienststart\nund Startfehler prüfen.", "Indisponible. Vérifiez le démarrage du service\net son erreur éventuelle.", ko: "준비되지 않았습니다. 서비스가 정상적으로 시작되었는지 확인하세요.\n시작 오류의 세부 내용을 확인하세요.");
    private static readonly I18nText HostPortInUseTitle = new I18nText("Port 9070 is already in use", "端口 9070 已被占用",
      "連接埠 9070 已被占用", "El puerto 9070 está ocupado", "ポート 9070 は使用中です", "Port 9070 ist belegt",
      "Le port 9070 est occupé", ko: "포트 9070이 사용 중입니다");
    private static readonly I18nText HostPortInUseAdvice = new I18nText(
      "Please close the program using this port.", "请退出占用该端口的程序。", "請關閉占用此連接埠的程式。",
      "Cierre el programa que usa este puerto.", "このポートを使用しているプログラムを終了してください。",
      "Bitte schließen Sie das Programm, das diesen Port verwendet.", "Veuillez fermer le programme qui utilise ce port.",
      ko: "이 포트를 사용하는 프로그램을 종료하세요.");

    internal static string HostPortWarningTitle => I18n.Resolve(HostPortInUseTitle.ToString());
    internal static string HostPortWarningDetails => I18n.Resolve(HostPortInUseAdvice.ToString());

    private static readonly I18nText Editors = new I18nText("IDE bridges", "IDE 插件", "IDE 外掛程式", "Puentes IDE", "IDE プラグイン", "IDE-Erweiterungen", "Extensions IDE", ko: "IDE 브리지");
    private static readonly I18nText Connected = new I18nText("connected", "已连接", "已連線", "conectado", "接続済み", "verbunden", "connecté", ko: "연결됨");
    private static readonly I18nText Disconnected = new I18nText("not connected", "未连接", "未連線", "sin conexión", "未接続", "nicht verbunden", "non connecté", ko: "연결되지 않음");
    private static readonly I18nText InstalledDisconnected = new I18nText("Fast Bridge installed; not connected", "Fast Bridge 已安装，未连接", "Fast Bridge 已安裝，未連線", "Fast Bridge instalado; sin conexión", "Fast Bridge 導入済み・未接続", "Fast Bridge installiert; nicht verbunden", "Fast Bridge installé ; non connecté", ko: "Fast Bridge 설치됨, 연결되지 않음");
    private static readonly I18nText PluginMissing = new I18nText("Fast Bridge not installed", "未安装 Fast Bridge", "未安裝 Fast Bridge", "Fast Bridge no instalado", "Fast Bridge 未導入", "Fast Bridge nicht installiert", "Fast Bridge non installé", ko: "Fast Bridge 설치되지 않음");
    private static readonly I18nText PluginUnknown = new I18nText("Fast Bridge installation unverified", "Fast Bridge 安装状态未知", "Fast Bridge 安裝狀態未知", "Instalación de Fast Bridge sin verificar", "Fast Bridge の導入状態は未確認", "Fast-Bridge-Installation unbestätigt", "Installation de Fast Bridge non vérifiée", ko: "Fast Bridge 설치 여부 확인되지 않음");
    private static readonly I18nText ConnectionUnknown = new I18nText("Fast Bridge connection unverified", "Fast Bridge 连接尚未验证", "Fast Bridge 連線尚未驗證", "Conexión Fast Bridge sin verificar", "Fast Bridge 接続は未確認", "Fast-Bridge-Verbindung unbestätigt", "Connexion Fast Bridge non vérifiée", ko: "Fast Bridge 연결 확인되지 않음");
    private static readonly I18nText InstallationUnknown = new I18nText("IDE installation unverified", "IDE 安装状态未知", "IDE 安裝狀態未知", "Instalación del IDE sin verificar", "IDE の導入状態は未確認", "IDE-Installation unbestätigt", "Installation IDE non vérifiée", ko: "IDE 설치 여부 확인되지 않음");

    private static readonly I18nText RpcTitle = new I18nText("RPC connections", "RPC 连接", "RPC 連線", "Conexiones RPC", "RPC 接続", "RPC-Verbindungen", "Connexions RPC", ko: "RPC 연결");
    private static readonly I18nText SessionUnavailable = new I18nText("session unavailable", "会话不可用", "工作階段不可用", "sesión no disponible", "セッション利用不可", "Sitzung nicht verfügbar", "session indisponible", ko: "세션 사용 불가");
    private static readonly I18nText NotChecked = new I18nText("not verified", "尚未验证", "尚未驗證", "sin verificar", "未確認", "noch nicht geprüft", "non vérifié", ko: "확인되지 않음");
    private static readonly I18nText RequestSucceeded = new I18nText("request succeeded", "本次请求成功", "本次請求成功", "solicitud correcta", "今回の要求は成功", "Anfrage erfolgreich", "requête réussie", ko: "요청 성공");
    private static readonly I18nText RequestFailed = new I18nText("request failed", "本次请求失败", "本次請求失敗", "solicitud fallida", "今回の要求は失敗", "Anfrage fehlgeschlagen", "échec de la requête", ko: "요청 실패");
    private static readonly I18nText RequestTimedOut = new I18nText("request timed out", "本次请求超时", "本次請求逾時", "solicitud agotada", "今回の要求は時間切れ", "Zeitüberschreitung", "délai de requête dépassé", ko: "요청 시간 초과");
    private static readonly I18nText SubscriptionHint = new I18nText("The current authenticated message subscription is connected; this does not verify every operation.", "当前已鉴权的消息订阅保持连接，不代表所有业务操作均已验证。", "目前已驗證的訊息訂閱保持連線，不代表所有操作均已驗證。", "La suscripción autenticada está conectada; no verifica todas las operaciones.", "認証済みメッセージ購読が接続中です。全操作の確認ではありません。", "Das authentifizierte Nachrichtenabonnement ist verbunden; nicht alle Vorgänge sind geprüft.", "L’abonnement authentifié est connecté ; cela ne vérifie pas toutes les opérations.", ko: "현재 인증된 메시지 구독이 연결되어 있습니다. 모든 작업이 검증되었음을 의미하지는 않습니다.");
    private static readonly I18nText RequestHint = new I18nText("The existing local diagnostics request returned a valid response from this Node session.", "本次已有的本地诊断请求已收到当前 Node 会话的有效响应。", "本次既有的本機診斷請求已收到目前 Node 工作階段的有效回應。", "El diagnóstico local recibió una respuesta válida de esta sesión Node.", "今回のローカル診断要求に現在の Node セッションが正常応答しました。", "Die lokale Diagnose erhielt eine gültige Antwort dieser Node-Sitzung.", "Le diagnostic local a reçu une réponse valide de cette session Node.", ko: "기존 로컬 진단 요청이 현재 Node 세션에서 유효한 응답을 받았습니다.");


    private static string Field(JObject item, string name) => item?[name]?.Type == JTokenType.String ? (string)item[name] : null;

    /// <summary>Formats a supplied bounded snapshot; rendering never discovers applications or reads user profiles.</summary>
    internal static string DescribeEditors(JArray services) {
      var rows = "";
      var ids = new[] { "idea", "visualStudio", "vscode" };
      var names = new[] { "IntelliJ IDEA", "Visual Studio", "VS Code" };
      for (var index = 0; index < ids.Length; index++) {
        var matches = services?.OfType<JObject>().Where(item => Field(item, "id") == ids[index]).ToArray();
        var service = matches?.Length == 1 ? matches[0] : null;
        var installation = Field(service, "installation");
        if (installation == "absent") continue;
        I18nText state;
        if (installation != "present") state = InstallationUnknown;
        else if (Field(service, "plugin") == "installed") state = Field(service, "connection") == "connected" ? Connected :
          Field(service, "connection") == "unverified" ? ConnectionUnknown : InstalledDisconnected;
        else state = Field(service, "plugin") == "absent" ? PluginMissing : PluginUnknown;
        var ready = state == Connected;
        var icon = installation == "present" ? (ready ? Success(IconFont.code) : IconFont.code) + " " : "";
        rows += "|" + icon + names[index] + "|" + (ready ? Success(state.ToString()) : state.ToString()) + "|\n";
      }
      return rows.Length == 0 ? "" : "\n\n### " + Editors + "\n\n|IDE|Fast Bridge|\n|===|===|\n" + rows;
    }

    // Use the application's Markdown styles, never pre-rendered or hand-edited XAML.
    private static string Success(string text) => "++" + text + "++";
    private static string Warning(string text) => "**" + text + "**";

    private static string Row(I18nText purpose, int preferred, int actual, string glyph = null) {
      var label = (glyph == null ? "" : glyph + " ") + purpose;
      var status = actual <= 0 ? Pending.ToString() : actual == preferred ? Listening.ToString() : Conflict.ToString();
      return "|" + label + "|" + preferred + " → " + (actual > 0 ? actual.ToString() : "—") + "|" +
        (actual > 0 && actual != preferred ? Warning(status) : actual > 0 ? Success(status) : status) + "|\n";
    }

    private static string Address(I18nText purpose, int port, string prefix) {
      if (port == 0) return purpose + ": " + Pending + "\n";
      var address = prefix + port;
      return purpose + ": " + address + " " + MarkdownRenderer.copyUi(address) + "\n";
    }

    private static string Advice(I18nText purpose, int preferred, int actual, I18nText action) {
      if (actual == preferred) return "";
      var pending = purpose == HostRpc && HostPortInUse ? HostPortWarningTitle + "\n" + HostPortWarningDetails : PendingAdvice.ToString();
      var text = actual == 0 ? pending : string.Format(I18n.Resolve(action.ToString()), actual, preferred);
      return "'\n**" + purpose + "**\n" + text + "\n'\n\n";
    }

    internal static string Describe() => Describe(NodeServiceSession.CaptureRpcDiagnostics());

    internal static string Describe(NodeServiceSession.RpcDiagnostics diagnostics) {
      return Describe(diagnostics.Ports, HostPort, diagnostics);
    }

    // Compatibility for existing format-only callers. Channel readiness is not RPC evidence.
    internal static string Describe(int[] ports, bool connected, int hostPort) => Describe(ports, hostPort, null);

    private static string SubscriptionState(bool available, bool subscribed) {
      if (!available) return SessionUnavailable.ToString();
      return subscribed ? "[" + Success(Connected.ToString()) + "](" + SubscriptionHint + ")" : NotChecked.ToString();
    }

    private static string RequestState(NodeServiceSession.RpcDiagnostics diagnostics) {
      if (diagnostics == null) return NotChecked.ToString();
      if (!diagnostics.NodeSessionAvailable) return SessionUnavailable.ToString();
      switch (diagnostics.NodeRequest) {
        case NodeServiceSession.RpcRequestState.Succeeded: return "[" + Success(RequestSucceeded.ToString()) + "](" + RequestHint + ")";
        case NodeServiceSession.RpcRequestState.Failed: return Warning(RequestFailed.ToString());
        case NodeServiceSession.RpcRequestState.TimedOut: return Warning(RequestTimedOut.ToString());
        default: return NotChecked.ToString();
      }
    }

    private static string DescribeRpc(NodeServiceSession.RpcDiagnostics diagnostics) {
      var hostState = diagnostics == null ? NotChecked.ToString() : SubscriptionState(diagnostics.NodeSessionAvailable, diagnostics.NodeSubscribed);
      var pythonState = diagnostics == null ? NotChecked.ToString() : SubscriptionState(diagnostics.PythonSessionAvailable, diagnostics.PythonSubscribed);
      return "\n\n### " + RpcTitle + "\n\n|RPC|" + Status + "|\n|===|===|\n" +
        "|Host RPC (Node → Host)|" + hostState + "|\n" +
        "|Node RPC (Host → Node)|" + RequestState(diagnostics) + "|\n" +
        "|Python RPC (Python → Host)|" + pythonState + "|\n";
    }

    /// <summary>Formats one captured snapshot as native Markdown, without further service reads.</summary>
    private static string Describe(int[] ports, int hostPort, NodeServiceSession.RpcDiagnostics diagnostics) {
      return "\n\n### " + Title + "\n\n|" + Purpose + "|" + Ports + "|" + Status + "|\n|===|===|===|\n" +
        Row(Api, 9073, ports[2]) + Row(HostRpc, 9070, hostPort, IconFont.fastLogo) +
        Row(NodeRpc, 9071, ports[0], IconFont.js) + Row(Bridge, 9072, ports[1]) + "\n" +
        Advice(HostRpc, 9070, hostPort, diagnostics != null && diagnostics.NodeSubscribed ? InternalReady : InternalPending) +
        Advice(NodeRpc, 9071, ports[0], diagnostics != null && diagnostics.NodeRequest == NodeServiceSession.RpcRequestState.Succeeded ? InternalReady : InternalPending) +
        Advice(Api, 9073, ports[2], ApiAdvice) +
        Advice(Bridge, 9072, ports[1], BridgeAdvice) +
        Address(Api, ports[2], "http://127.0.0.1:") +
        DescribeRpc(diagnostics);
    }

  }
}
