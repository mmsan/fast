using System;

namespace fast.cmds
{
    /// <summary>
    /// 执行命令
    /// </summary>
    [Serializable]
    class FocusCmdRunBean
    {
        public string id { get; set; }
        public string args { get; set; }
    }
}