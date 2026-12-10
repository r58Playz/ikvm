#if !IMPORTER && !EXPORTER && !FIRST_PASS

using System;
using System.Collections.Concurrent;

namespace IKVM.Runtime
{

    /// <summary>
    /// The classes whose static initializer has FINISHED (IKVM_MH_INIT_DONE, Unsafe.shouldBeInitialized), as the
    /// initializers report it: every class initializer IKVM compiles calls <see cref="ByteCodeHelper.ClassInitDone"/>
    /// with its own type when it returns normally (Compiler, FinishContext), and <see cref="RuntimeJavaType.RunClassInit"/>
    /// records a remapped class, whose initializer is a CoreLib type's. An initializer that threw never records. The CLR has
    /// no query for this, and RuntimeHelpers.RunClassConstructor cannot stand in for one: it returns at once on the thread
    /// running the initializer. This replaced asking the runtime (mono's vtable->initialized, which only the wasm fork's
    /// runtime exported). Keyed by the type's RuntimeTypeHandle value; IKVM's dynamic assemblies are not collectible.
    /// </summary>
    static class ClassInitTracker
    {

        static readonly ConcurrentDictionary<nint, bool> done = new();

        internal static void Done(RuntimeTypeHandle type) => done.TryAdd(type.Value, true);

        internal static bool IsDone(Type type) => done.ContainsKey(type.TypeHandle.Value);

    }

}

#endif
