using System;

namespace fast.cmds
{
    /// <summary>
    /// 由jsServer返回的命令信息, 执行命令时通知js执行对应id的命令
    /// </summary>
    [Serializable]
    public class ClipboardReturntBean
    {
        public string name { get; set; }
        public string tip { get; set; }
        public string tips { get; set; }
        public string id { get; set; }
        public string filePath { get; set; }
        public string icon { get; set; }
        public bool isShowLater { get; set; }
        public bool canArgs { get; set; }
        public bool needsEncryptionPassword { get; set; }
        public bool isDefault { get; set; } // 不用过滤就显示

      
    }
}
