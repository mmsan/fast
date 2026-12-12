using System;

namespace fast.loader
{
    /// <summary>
    /// AttributeTargets.Class　→　注解在类上
    /// AllowMultiple = false　→　不能创建多个该属性
    /// Inherited = false　→　被注解的类被继承时  该属性不会被继承
    /// </summary>
    [AttributeUsage(AttributeTargets.Class, Inherited = false)]
    public class Loader : Attribute
    {

    }
    
}
