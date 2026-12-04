using System;

namespace fast.cmds
{
    [Serializable]
    class JsResultBean
    {

        public long autoDotResponseId { get; set; }
        public bool success { get; set; }
        public string autoDotToken { get; set; }
        public string title { get; set; }
        public string type { get; set; }
        public string Tag { get; set; }
        public string content { get; set; }
        public string scriptId { get; set; }
        public string sourceId { get; set; }
        public bool? scriptLog { get; set; }
        public bool? isLaterDisplay { get; set; }
        public bool? isAutoClose { get; set; }
        public bool? isError { get; set; }
        public string filePath { get; set; }
    }
}
