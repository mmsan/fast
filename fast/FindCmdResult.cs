using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace fast.cmds
{
    public class FindCmdResult
    {
        public List<CmdBean> higherQuery;
        public List<CmdBean> lowerQuery;


        public FindCmdResult()
        {
            higherQuery = new List<CmdBean>();
            lowerQuery = new List<CmdBean>();
        }
    }
}
