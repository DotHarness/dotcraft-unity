using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json.Linq;
#if DOTCRAFT_CORECLR
using UnityEngine;
using UnityEngine.Assemblies;
#endif

namespace DotCraft.Unity
{
    static class TargetAssemblies
    {
        public static IReadOnlyList<Assembly> Loaded() =>
#if DOTCRAFT_CORECLR
            CurrentAssemblies.GetLoadedAssemblies();
#else
            AppDomain.CurrentDomain.GetAssemblies();
#endif

        public static string PathOf(Assembly assembly)
        {
            try
            {
#if DOTCRAFT_CORECLR
                return assembly.GetLoadedAssemblyPath();
#else
                return assembly.Location;
#endif
            }
            catch (NotSupportedException) { return null; }
        }

        public static string[] References() =>
            Loaded().Concat(new[] { typeof(Bridge).Assembly, typeof(JObject).Assembly })
                .Where(assembly => !assembly.IsDynamic).Select(PathOf).Where(File.Exists)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }
}
