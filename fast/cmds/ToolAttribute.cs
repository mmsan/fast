using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace fast.cmds
{
    /// <summary>
    /// AttributeTargets.Class　→　注解在类上
    /// AllowMultiple = false　→　不能创建多个该属性
    /// Inherited = false　→　被注解的类被继承时  该属性不会被继承
    /// </summary>
    [AttributeUsage(AttributeTargets.Class, Inherited = false)]
    public class ToolAttribute : Attribute
    {
        public string Name { get; set; }
        /// <summary>Names a static locale dictionary on the command class for inline command-name translations.</summary>
        public string NameTranslations { get; set; }
        /// <summary>Previous display names accepted as search aliases without changing the tool binding.</summary>
        public string[] SearchAliases { get; set; }
        public bool IsUseForTopWindow { get; set; }
        public bool canArgs { get; set; }
        public string OnlyForProcessName { get; set; }
        public string Tip { get; set; }
        public string Tips { get; set; }
        public bool AllowMultiple { get; set; }

    }
    
}
