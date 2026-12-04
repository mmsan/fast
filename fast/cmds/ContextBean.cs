using System;

namespace fast.cmds
{
    /// <summary>
    /// js命令的环境上下文
    /// </summary>
    [Serializable]
    class ContextBean
    {
        public string title { get; set; } // 当前窗口名
        public string process { get; set; } // 当前窗口进程名(没有.exe)
        public string currentDir { get; set; } // 当前窗口路径(针对文件夹)
        public string version { get; set; } // fast 文件版本
        public string path { get; set; } // fast 文件版本

    }
}