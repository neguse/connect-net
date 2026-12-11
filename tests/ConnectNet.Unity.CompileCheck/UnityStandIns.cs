using System;

// What WebGLFetch.cs uses of Unity, so that it compiles here.

namespace AOT
{
    [AttributeUsage(AttributeTargets.Method)]
    public sealed class MonoPInvokeCallbackAttribute : Attribute
    {
        public MonoPInvokeCallbackAttribute(Type type)
        {
        }
    }
}

namespace UnityEngine
{
    public static class Debug
    {
        public static void LogException(Exception exception)
        {
        }
    }
}
