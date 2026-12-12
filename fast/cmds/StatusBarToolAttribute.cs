using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace fast.cmds
{
    /// <summary>
    /// AttributeTargets.Class　→　注解在类上
    /// AllowMultiple = false　→　不能创建多个该属性
    /// Inherited = false　→　被注解的类被继承时  该属性不会被继承
    /// </summary>
    [AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
    public class StatusBarToolAttribute : Attribute
    {
        public string Name { get; set; }
    }
}
