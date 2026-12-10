#if !IMPORTER && !EXPORTER && !FIRST_PASS

using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;

namespace System.Runtime.CompilerServices
{

    /// <summary>
    /// Matched by name by both CLRs (CoreCLR's friend-assembly info, mono's class.c ignores_access_checks_to); the BCL
    /// does not define it.
    /// </summary>
    [AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
    sealed class IgnoresAccessChecksToAttribute : Attribute
    {

        public IgnoresAccessChecksToAttribute(string assemblyName)
        {
            AssemblyName = assemblyName;
        }

        public string AssemblyName { get; }

    }

}

namespace IKVM.Runtime
{

    /// <summary>
    /// CLR access is not Java access. IKVM enforces Java's rules itself, when it links (IllegalAccessError), and the code it
    /// emits at run time then reaches members the CLR would refuse: a hidden lambda class calling its nestmate host's
    /// private lambda$ method, a privileged invoke compiled as a direct call (JVM.PrivilegedDirect), a relinked
    /// generation-2 body on a scratch type reading a superclass's protected field in another assembly (RelinkBackend). So
    /// every IKVM dynamic assembly carries [IgnoresAccessChecksTo] for itself, every other IKVM dynamic assembly,
    /// IKVM.Runtime, and every Java assembly IKVM makes a class loader for (IKVM.Java and the ikvmc-compiled libraries),
    /// including the ones defined or loaded after it. CoreCLR re-reads the attribute when one is added
    /// (comdynamic.cpp UpdateCachedFriendAssemblyInfo), as does the wasm fork's mono (assembly.c
    /// mono_assembly_reload_friends); stock mono reads it once. Until 2026-12-09 IKVM ran without these only because the
    /// fork's mono skips access checks altogether (e4cda5762c5, kept for another port); the fork's MONO_ACCESS_AUDIT=1
    /// reports any access that still relies on that, and IKVM_ACCESS_GRANTS=0 is its positive control.
    /// </summary>
    static class AccessGrants
    {

        static readonly object sync = new();
        static readonly List<AssemblyBuilder> builders = new();
        static readonly List<string> targets = new();
        static readonly ConstructorInfo ctor = typeof(System.Runtime.CompilerServices.IgnoresAccessChecksToAttribute).GetConstructor(new[] { typeof(string) });

        /// <summary>Attributes added; printed with the lazybody statistics.</summary>
        internal static int Granted;

        /// <summary>
        /// A new IKVM dynamic assembly: it is granted every Java assembly and every IKVM dynamic assembly, itself included,
        /// and the earlier dynamic assemblies are granted it.
        /// </summary>
        internal static void AddDynamic(RuntimeContext context, AssemblyBuilder assembly)
        {
            if (JVM.AccessGrants == false)
                return;

            lock (sync)
            {
                AddTargetLocked(typeof(AccessGrants).Assembly.GetName().Name);
                var baseAssembly = context.Resolver.ResolveBaseAssembly()?.AsReflection();
                if (baseAssembly != null)
                    AddTargetLocked(baseAssembly.GetName().Name);

                AddTargetLocked(assembly.GetName().Name);
                builders.Add(assembly);
                foreach (var name in targets)
                    Grant(assembly, name);
            }
        }

        /// <summary>
        /// A Java assembly IKVM made a class loader for: every IKVM dynamic assembly, now and later, is granted it.
        /// </summary>
        internal static void AddJavaAssembly(Assembly assembly)
        {
            if (JVM.AccessGrants == false || assembly is AssemblyBuilder)
                return;

            lock (sync)
                AddTargetLocked(assembly.GetName().Name);
        }

        static void AddTargetLocked(string name)
        {
            if (targets.Contains(name))
                return;

            targets.Add(name);
            foreach (var builder in builders)
                Grant(builder, name);
        }

        /// <summary>Under <see cref="sync"/>: the runtime serializes nothing for an assembly's attributes.</summary>
        static void Grant(AssemblyBuilder builder, string name)
        {
            builder.SetCustomAttribute(new CustomAttributeBuilder(ctor, new object[] { name }));
            Granted++;
        }

    }

}

#endif
