using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace fast.tools
{
    public interface IArgs
    {
      /// <summary>
      /// 接收命令参数
      /// </summary>
      /// <param name="args"></param>
      void SetArgs(string[] args);
    }
}
