using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace fast.cmds
{
    ///属性名 将作为批处理的变量名
    /// bat文件中使用方法:
    /// %TopWindowTitle%
    /// %TopWindowProcessName%
    public static class BatVar
    {
        public static string TopWindowTitle { get; set; }
        public static string TopWindowProcessName { get; set; }
    }
}
