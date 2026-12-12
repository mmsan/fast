using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using fast.cmds;

namespace fast.utils
{
    public class UTypes
    {
        private static Type[] types;

        static UTypes()
        {
            Assembly assembly = Assembly.GetExecutingAssembly();
            types = assembly.GetTypes();
        }
        public static Type[] GetAllTypes()
        {       
            return types;
        }

    }
}
