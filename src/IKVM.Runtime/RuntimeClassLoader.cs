/*
  Copyright (C) 2002-2015 Jeroen Frijters

  This software is provided 'as-is', without any express or implied
  warranty.  In no event will the authors be held liable for any damages
  arising from the use of this software.

  Permission is granted to anyone to use this software for any purpose,
  including commercial applications, and to alter it and redistribute it
  freely, subject to the following restrictions:

  1. The origin of this software must not be misrepresented; you must not
     claim that you wrote the original software. If you use this software
     in a product, an acknowledgment in the product documentation would be
     appreciated but is not required.
  2. Altered source versions must be plainly marked as such, and must not be
     misrepresented as being the original software.
  3. This notice may not be removed or altered from any source distribution.

  Jeroen Frijters
  jeroen@frijters.net
  
*/

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

using IKVM.Runtime.Accessors.Java.Lang;
using IKVM.CoreLib.Diagnostics;

#if NETCOREAPP
using System.Runtime.Loader;
#endif

#if IMPORTER || EXPORTER
using IKVM.Reflection;

using Type = IKVM.Reflection.Type;
using ProtectionDomain = System.Object;
#else
using System.Reflection;

using ProtectionDomain = java.security.ProtectionDomain;
using System.Collections.Immutable;
using System.Text;
#endif

#if IMPORTER
using IKVM.Tools.Importer;
#endif

namespace IKVM.Runtime
{

    /// <summary>
    /// Runtime support for a class loader.
    /// </summary>
    class RuntimeClassLoader
    {

        readonly RuntimeContext context;

#if !IMPORTER && !FIRST_PASS && !EXPORTER

        ClassLoaderAccessor classLoaderAccessor;
        ClassLoaderAccessor ClassLoaderAccessor => JVM.Internal.BaseAccessors.Get(ref classLoaderAccessor);

        protected java.lang.ClassLoader javaClassLoader;

#endif

#if !EXPORTER
        RuntimeJavaTypeFactory factory;
#endif // !EXPORTER
        readonly Dictionary<string, RuntimeJavaType> types = new Dictionary<string, RuntimeJavaType>();
        // Relink hooks run from arbitrary Java methods and therefore under arbitrary loader, type-init and
        // application locks. They must not take `types`. Mirror only fully published, non-unloadable entries
        // here so dependency readiness is a genuinely lock-free query.
        readonly ConcurrentDictionary<string, byte> publishedTypes = new ConcurrentDictionary<string, byte>();
        readonly ConcurrentDictionary<string, byte> publishedDefinedTypes = new ConcurrentDictionary<string, byte>();
        readonly Dictionary<string, Thread> defineClassInProgress = new Dictionary<string, Thread>();
        static int activeClassDefinitions;
        /// <summary>LinkNoLoad references rescued by an already-loaded bootstrap class. Non-zero is the
        /// healthy reading: each one is a __dynamic_* site generation 2 would otherwise have invented.</summary>
        internal static int NoLoadFoundInBootstrap;
        static long classDefinitionVersion;
        List<IntPtr> nativeLibraries;
        readonly CodeGenOptions codegenoptions;

        /// <summary>
        /// Initializes a new instance.
        /// </summary>
        /// <param name="context"></param>
        /// <param name="codegenoptions"></param>
        /// <param name="javaClassLoader"></param>
        internal RuntimeClassLoader(RuntimeContext context, CodeGenOptions codegenoptions, object javaClassLoader)
        {
            this.context = context ?? throw new ArgumentNullException(nameof(context));
            this.codegenoptions = codegenoptions;
#if !IMPORTER && !FIRST_PASS && !EXPORTER
            this.javaClassLoader = (java.lang.ClassLoader)javaClassLoader;
#endif
        }

        /// <summary>
        /// Gets the <see cref="IDiagnosticHandler"/> events originated by this class loader should be sent to.
        /// </summary>
        public virtual IDiagnosticHandler Diagnostics => Context.Diagnostics;

#if IMPORTER || EXPORTER

        internal void SetRemappedType(Type type, RuntimeJavaType tw)
        {
            lock (types)
                types.Add(tw.Name, tw);

			context.ClassLoaderFactory.globalTypeToTypeWrapper.TryAdd(type, tw);

            context.ClassLoaderFactory.remappedTypes.Add(type, tw.Name);
        }

#endif

        /// <summary>
        /// Gets a reference to the <see cref="RuntimeContext"/> that this <see cref="RuntimeClassLoader"/> is hosted within.
        /// </summary>
        public RuntimeContext Context => context;

        // return the TypeWrapper if it is already loaded, this exists for DynamicTypeWrapper.SetupGhosts
        // and implements ClassLoader.findLoadedClass()
        internal RuntimeJavaType FindLoadedClass(string name)
        {
            if (name.Length > 1 && name[0] == '[')
                return FindOrLoadArrayClass(name, LoadMode.Find);

            RuntimeJavaType tw;
            lock (types)
                types.TryGetValue(name, out tw);

            return tw ?? FindLoadedClassLazy(name);
        }

        /// <summary>
        /// The class registered with this loader under the given name, or null; searches nowhere else.
        /// </summary>
        protected RuntimeJavaType FindRegisteredClass(string name)
        {
            lock (types)
                return types.TryGetValue(name, out var tw) ? tw : null;
        }

        internal virtual bool IsClassPublished(string name) => publishedTypes.ContainsKey(name);

        /// <summary>Tests defining-loader publication without consulting <c>types</c>.</summary>
        internal bool IsClassPublishedBy(string name, RuntimeClassLoader definingLoader) =>
            ReferenceEquals(this, definingLoader) && publishedDefinedTypes.ContainsKey(name);

        internal void PublishClass(RuntimeJavaType tw)
        {
            if (tw != null && !tw.IsUnloadable)
                publishedTypes.TryAdd(tw.Name, 0);
        }

        internal void PublishDefinedClass(RuntimeJavaType tw)
        {
            if (tw != null && !tw.IsUnloadable)
            {
                publishedTypes.TryAdd(tw.Name, 0);
                publishedDefinedTypes.TryAdd(tw.Name, 0);
            }
        }

        internal static bool HasActiveClassDefinitions => Volatile.Read(ref activeClassDefinitions) != 0;

        /// <summary>
        /// wasm fork (IKVM_LAZY_SIGLOAD): how many Java loadClass calls and class definitions THIS thread is inside. A
        /// Mixin transform runs inside Knot's loadClass, so non-zero means "do not start a speculative load here"
        /// (ByteCodeHelper.LoadSignatureClasses defers to a later probe).
        /// </summary>
        [ThreadStatic]
        internal static int ThreadLoadDepth;

        internal static long ClassDefinitionVersion => Interlocked.Read(ref classDefinitionVersion);

        protected virtual RuntimeJavaType FindLoadedClassLazy(string name)
        {
            return null;
        }

        internal RuntimeJavaType RegisterInitiatingLoader(RuntimeJavaType tw)
        {
            Debug.Assert(tw != null);
            Debug.Assert(!tw.IsUnloadable);
            Debug.Assert(!tw.IsPrimitive);

            try
            {
                // critical code in the finally block to avoid Thread.Abort interrupting the thread
            }
            finally
            {
                tw = RegisterInitiatingLoaderCritical(tw);
            }

            return tw;
        }

        RuntimeJavaType RegisterInitiatingLoaderCritical(RuntimeJavaType tw)
        {
            RuntimeJavaType result = tw;
            lock (types)
            {
                types.TryGetValue(tw.Name, out var existing);
                if (existing != tw)
                {
                    if (existing != null)
                    {
                        // another thread beat us to it, discard the new TypeWrapper and
                        // return the previous one
                        result = existing;
                    }
                    else
                    {
                        // NOTE if types.ContainsKey(tw.Name) is true (i.e. the value is null),
                        // we currently have a DefineClass in progress on another thread and we've
                        // beaten that thread to the punch by loading the class from a parent class
                        // loader instead. This is ok as DefineClass will throw a LinkageError when
                        // it is done.
                        types[tw.Name] = tw;
                    }
                }
            }

            PublishClass(result);
            return result;
        }

        internal bool EmitSymbols => (codegenoptions & CodeGenOptions.EmitSymbols) != 0;

        internal bool EmitStackTraceInfo => (codegenoptions & CodeGenOptions.NoStackTraceInfo) == 0;

        internal bool StrictFinalFieldSemantics => (codegenoptions & CodeGenOptions.StrictFinalFieldSemantics) != 0;

        internal bool NoJNI => (codegenoptions & CodeGenOptions.NoJNI) != 0;

        internal bool RemoveAsserts => (codegenoptions & CodeGenOptions.RemoveAsserts) != 0;

        // .NET serialization of Java objects (through BinaryFormatter, which .NET 9 removed) needs IKVM interop streams
        // that only IKVM's JDK 8 java.io had
        internal bool NoAutomagicSerialization => true;

        internal bool DisableDynamicBinding => (codegenoptions & CodeGenOptions.DisableDynamicBinding) != 0;

        internal bool EmitNoRefEmitHelpers => (codegenoptions & CodeGenOptions.NoRefEmitHelpers) != 0;

        internal bool RemoveUnusedFields => (codegenoptions & CodeGenOptions.RemoveUnusedFields) != 0;

        internal bool EnableOptimizations => (codegenoptions & CodeGenOptions.DisableOptimizations) == 0;

#if !IMPORTER && !EXPORTER
#if FIRST_PASS == false

        /// <summary>
        /// Returns <c>true</c> if the class loader is considered trusted.
        /// </summary>
        /// <remarks>
        /// Implementation of Hotspot's java_lang_ClassLoader::is_trusted_loader(). 
        /// </remarks>
        internal bool IsTrusted
        {
            get
            {
                var scl = ClassLoaderAccessor.GetScl();

                // are we within the parent hierarchy of the system class loader?
                for (var cl = scl; cl != null; cl = ClassLoaderAccessor.GetParent(cl))
                    if (javaClassLoader == cl)
                        return true;

                return false;
            }
        }

#endif

        internal bool RelaxedClassNameValidation
        {
            get
            {
#if FIRST_PASS
                return true;
#else
                return JVM.RelaxedVerification && (javaClassLoader == null || IsTrusted);
#endif
            }
        }

#endif

        protected virtual void CheckProhibitedPackage(string className)
        {
            if (className.StartsWith("java.", StringComparison.Ordinal))
                throw new JavaSecurityException("Prohibited package name: " + className.Substring(0, className.LastIndexOf('.')));
        }

        /// <summary>
        /// Returns true if loading a class through this loader may invoke user-defined loadClass code.
        /// Lazy (OpenJDK-aligned) linking only applies to classes defined by such loaders; all other
        /// loaders resolve classes without observable side effects and continue to link eagerly.
        /// </summary>
        internal virtual bool InvokesUserLoadClass
        {
            get
            {
#if !IMPORTER && !FIRST_PASS && !EXPORTER
                return javaClassLoader != null;
#else
                return false;
#endif
            }
        }

        /// <summary>
        /// Returns true if classes defined by this loader link lazily (<see cref="LoadMode.LinkLazy"/>): their constant
        /// pool and member signatures resolve without invoking user loadClass, and anything not yet loaded is resolved at
        /// first execution, as HotSpot does.
        /// </summary>
        internal bool LinksLazily
        {
            get
            {
#if !IMPORTER && !FIRST_PASS && !EXPORTER
                return JVM.LazyClassLoading && InvokesUserLoadClass;
#else
                return false;
#endif
            }
        }

        /// <summary>
        /// The mode a member of a class defined by this loader links its signature with when it is linked on behalf of
        /// another class (a base method an override is checked against, a functional interface's methods, ...): what
        /// the class's own finish would use, so linking it early cannot invoke user loadClass where HotSpot would not.
        /// Inside the relink drain nothing may load at all (<see cref="LoadMode.LinkNoLoad"/>).
        /// </summary>
        internal LoadMode CurrentLinkMode
        {
            get
            {
#if !IMPORTER && !FIRST_PASS && !EXPORTER
                if (ByteCodeHelper.InRelinkDrain)
                    return LoadMode.LinkNoLoad;

                return LinksLazily ? LoadMode.LinkLazy : LoadMode.Link;
#else
                return LoadMode.Link;
#endif
            }
        }

#if !EXPORTER
        internal RuntimeJavaType DefineClass(ClassFile f, ProtectionDomain protectionDomain)
        {
#if !IMPORTER
            var dotnetAssembly = f.IKVMAssemblyAttribute;
            if (dotnetAssembly != null)
            {
                // It's a stub class generated by ikvmstub (or generated by the runtime when getResource was
                // called on a statically compiled class).
                RuntimeClassLoader loader;
                try
                {
                    loader = Context.ClassLoaderFactory.GetAssemblyClassLoaderByName(dotnetAssembly);
                }
                catch (Exception x)
                {
                    // TODO don't catch all exceptions here
                    throw new NoClassDefFoundError($"{f.Name} ({x.Message})");
                }

                var tw = loader.TryLoadClassByName(f.Name);
                if (tw == null)
                    throw new NoClassDefFoundError($"{f.Name} (type not found in {dotnetAssembly})");

                return RegisterInitiatingLoader(tw);
            }
#endif
            CheckProhibitedPackage(f.Name);

            // check if the class already exists if we're an AssemblyClassLoader
            if (FindLoadedClassLazy(f.Name) != null)
                throw new LinkageError("duplicate class definition: " + f.Name);

            RuntimeJavaType def;
            try
            {
                // critical code in the finally block to avoid Thread.Abort interrupting the thread
            }
            finally
            {
                def = DefineClassCritical(f, protectionDomain);
            }

            return def;
        }

#if !IMPORTER && !FIRST_PASS

        readonly System.Collections.Concurrent.ConcurrentDictionary<string, ClassImage> images = new(1, 4);
        readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string[] Changed, RuntimeClassLoader Loader)> imageAnswers = new(1, 4);

        /// <summary>
        /// Defines a class from the image its loader names for it (ikvm.lang.ClassImagePolicy), if the image has the class
        /// and was compiled from the same bytes, or the loader says so by giving none. Returns null when it has to be translated.
        /// </summary>
        internal RuntimeJavaType TryDefineFromImage(string name, byte[] bytes, ProtectionDomain protectionDomain)
        {
            if (name == null || javaClassLoader is not ikvm.lang.ClassImagePolicy policy)
                return null;

            var location = protectionDomain?.getCodeSource()?.getLocation();
            var image = GetImage(policy, policy.imageFor(name, location));
            var javaType = image?.Find(name, bytes);
            if (javaType == null)
            {
                if (ClassImage.PrintTranslated && bytes.Length != 0)
                    ClassImage.Print(name, bytes, javaClassLoader, location);
                return null;
            }

            CheckProhibitedPackage(name);
            return DefineClassCritical(name, () =>
            {
                // a class's superclass and superinterfaces are loaded before it is defined
                javaType.BaseTypeWrapper?.EnsureDefined();
                foreach (var iface in javaType.Interfaces)
                    iface.EnsureDefined();

                lock (types)
                {
                    if (types[name] != null)
                        throw new LinkageError("duplicate class definition: " + name);

                    types[name] = javaType;
                }

                javaType.SetDefined();
                javaType.ClassObject.pd = protectionDomain;
                PublishDefinedClass(javaType);
                Interlocked.Increment(ref ClassImage.Defined);
                return javaType;
            });
        }

        /// <summary>
        /// Whether this loader could define the class as that of the given image.
        /// </summary>
        internal bool CanDefineFromImage(string image, string name)
        {
            return javaClassLoader is ikvm.lang.ClassImagePolicy policy && GetImage(policy, image) is { } found && found.Has(name);
        }

        /// <summary>
        /// Whether the given image has a class of that name, whether this loader can use it or not.
        /// </summary>
        internal bool IsInImage(string image, string name)
        {
            return javaClassLoader is ikvm.lang.ClassImagePolicy policy && GetImage(policy, image) is { } found && found.Contains(name);
        }

        /// <summary>
        /// The image of the given name, loaded for this loader when it is first asked for; null if there is none it can use.
        /// </summary>
        ClassImage GetImage(ikvm.lang.ClassImagePolicy policy, string name)
        {
            if (name == null)
                return null;
            if (images.TryGetValue(name, out var image))
                return image;

            try
            {
                if (ClassImageFile.Open(policy, name) is { } file)
                {
                    AskAboutImage(file);
                    if (imageAnswers[name].Loader == this)
                        return LoadImage(file);
                }
            }
            catch (Exception e)
            {
                Diagnostics.GenericRuntimeError($"Class image {name} is not used: {e.Message}");
            }

            return images.GetOrAdd(name, (ClassImage)null);
        }

        /// <summary>
        /// Asks the loader's policy about an image and those it was compiled against: the classes it changes, and whose the
        /// image is. The answers are kept, as they are needed where the policy cannot be called.
        /// </summary>
        void AskAboutImage(ClassImageFile image)
        {
            var policy = (ikvm.lang.ClassImagePolicy)javaClassLoader;
            foreach (var file in image.WithReferences())
            {
                if (imageAnswers.ContainsKey(file.Name))
                    continue;

                var owner = policy.imageLoader(file.Name) is { } from ? Context.ClassLoaderFactory.GetClassLoaderWrapper(from) : this;
                if (owner != this && owner.javaClassLoader is ikvm.lang.ClassImagePolicy)
                    owner.AskAboutImage(file);
                imageAnswers[file.Name] = (policy.changedClasses(file.Name), owner);
            }
        }

        /// <summary>
        /// What the loader's policy said about an image, or one another was compiled against.
        /// </summary>
        internal (string[] Changed, RuntimeClassLoader Loader) GetImageAnswers(string image) => imageAnswers.TryGetValue(image, out var answers) ? answers : (null, this);

        /// <summary>
        /// Tells the policy that a class of an image in use is not this loader's (ClassImagePolicy.imageConflict).
        /// </summary>
        internal void NoteImageConflict(string image, string className)
        {
            try
            {
                ((ikvm.lang.ClassImagePolicy)javaClassLoader).imageConflict(image, className);
            }
            catch (Exception e)
            {
                Diagnostics.GenericRuntimeError($"Class image {image}: imageConflict failed: {e.Message}");
            }
        }

        /// <summary>
        /// Loads the assembly of an image for this loader, if it has not. Runs no Java code. Returns null for a file that is no
        /// assembly, and where an assembly can be loaded only once and another loader has it.
        /// </summary>
        internal ClassImage LoadImage(ClassImageFile file)
        {
            if (images.TryGetValue(file.Name, out var image))
                return image;

            lock (images)
            {
                if (images.TryGetValue(file.Name, out image))
                    return image;

                try
                {
#if NETCOREAPP
                    image = new ClassImage(file, this, GetImageLoadContext().LoadFromAssemblyPath(file.Path));
#else
                    var assembly = Assembly.LoadFrom(file.Path);
                    if (ClassImage.FromAssembly(assembly) == null)
                        image = new ClassImage(file, this, assembly);
#endif
                }
                catch (Exception e) when (e is BadImageFormatException or System.IO.IOException)
                {
                    // those that refer to it have their classes that do translated (ClassImage.Settle)
                    Diagnostics.GenericRuntimeError($"Class image {file.Name} is not used: {e.Message}");
                }

                return images[file.Name] = image;
            }
        }

#if NETCOREAPP

        ImageLoadContext imageContext;

        /// <summary>
        /// The load context of this loader's class images, or null if it can have none.
        /// </summary>
        internal AssemblyLoadContext GetImageLoadContext()
        {
            if (javaClassLoader is not ikvm.lang.ClassImagePolicy)
                return null;

            lock (images)
                return imageContext ??= new(this);
        }

        /// <summary>
        /// Where the assemblies of a loader's images are, and which ones their references to other images mean.
        /// </summary>
        sealed class ImageLoadContext : AssemblyLoadContext
        {

            readonly RuntimeClassLoader loader;

            internal ImageLoadContext(RuntimeClassLoader loader) :
                base($"class images of {loader}")
            {
                this.loader = loader;
            }

            protected override Assembly Load(AssemblyName name)
            {
                if (ClassImageFile.Find(name.Name) is { } file)
                    return loader.GetImageAnswers(name.Name).Loader.LoadImage(file)?.Assembly;

                var host = GetLoadContext(typeof(ClassImage).Assembly);
                return host == Default ? null : host.LoadFromAssemblyName(name);
            }

        }

#endif

        /// <summary>
        /// Adds the keys of the classes this loader has defined or found of which the condition holds.
        /// </summary>
        internal void AddClassKeys(HashSet<ulong> keys, Func<RuntimeJavaType, bool> condition)
        {
            lock (types)
                foreach (var kv in types)
                    if (condition(kv.Value))
                        keys.Add(ClassImageIndex.Key(kv.Key));
        }

#endif

        RuntimeJavaType DefineClassCritical(ClassFile classFile, ProtectionDomain protectionDomain)
        {
            return DefineClassCritical(classFile.Name, () => GetTypeWrapperFactory().DefineClassImpl(types, null, classFile, this, protectionDomain));
        }

        RuntimeJavaType DefineClassCritical(string name, Func<RuntimeJavaType> define)
        {
            // Cover the entire operation, including publication bookkeeping. Starting the count only after
            // taking `types`, or clearing it before the cleanup lock, leaves precisely the gaps in which the
            // relink worker can begin competing with a class definition.
            Interlocked.Increment(ref activeClassDefinitions);
            Interlocked.Increment(ref classDefinitionVersion);
            try
            {
                lock (types)
                {
                    if (types.ContainsKey(name))
                        throw new LinkageError($"duplicate class definition: {name}");

                    // mark the type as "loading in progress", so that we can detect circular dependencies.
                    types.Add(name, null);
                    defineClassInProgress.Add(name, Thread.CurrentThread);
                }
                ThreadLoadDepth++;
                try
                {
                    var def = define();
#if !IMPORTER && !FIRST_PASS
                    var drain = VerifierLoads.CurrentDrain;
                    if (drain != null)
                        Interlocked.Increment(ref LazyBodyStats.VerifyLoadNew);
                    if (JVM.TraceDefine && JVM.TraceDefineOf != "1" && name.Contains(JVM.TraceDefineOf))
                        Console.Error.WriteLine($"[IKVM define] {name} loader={javaClassLoader?.GetType().FullName ?? "<boot>"} at {Environment.StackTrace}");
                    else if (JVM.TraceDefine && JVM.TraceDefineOf == "1")
                        Console.Error.WriteLine($"[IKVM define] {name} loader={javaClassLoader?.GetType().FullName ?? "<boot>"} tid={Environment.CurrentManagedThreadId} drain={drain?.Name ?? "-"}");
#endif
                    return def;
                }
                finally
                {
                    ThreadLoadDepth--;
                    lock (types)
                    {
                        if (types[name] == null)
                        {
                            // if loading the class fails, we remove the indicator that we're busy loading the class,
                            // because otherwise we get a ClassCircularityError if we try to load the class again.
                            types.Remove(name);
                        }
                        defineClassInProgress.Remove(name);
                        Monitor.PulseAll(types);
                    }
                }
            }
            finally
            {
                Interlocked.Decrement(ref activeClassDefinitions);
                Interlocked.Increment(ref classDefinitionVersion);
            }
        }

        internal RuntimeJavaTypeFactory GetTypeWrapperFactory()
        {
            if (factory == null)
            {
                lock (this)
                {
                    try
                    {
                        // critical code in the finally block to avoid Thread.Abort interrupting the thread
                    }
                    finally
                    {
                        factory ??= context.DynamicClassLoaderFactory.GetOrCreate(this);
                    }
                }
            }

            return factory;
        }

#endif // !EXPORTER

        internal RuntimeJavaType LoadClassByName(string name)
        {
            return LoadClass(name, LoadMode.LoadOrThrow);
        }

        internal RuntimeJavaType TryLoadClassByName(string name)
        {
            return LoadClass(name, LoadMode.LoadOrNull);
        }

        internal RuntimeJavaType LoadClass(string name, LoadMode mode)
        {
            Profiler.Enter("LoadClass");

            try
            {
                var javaType = LoadRegisteredOrPendingClass(name, mode, out var pending);
                if (javaType != null)
                    return javaType;

                // a link that may not load met a class still being defined: it is not loaded yet, so link it as such
                if (pending)
                {
#if !EXPORTER
                    Interlocked.Increment(ref LazyBodyStats.PendingNoLoad);
#endif
                    return GetUnloadableJavaType(name);
                }

                if (name.Length > 1 && name[0] == '[')
                    javaType = FindOrLoadArrayClass(name, mode);
                else
                    javaType = LoadClassImpl(name, mode);

                if (javaType != null)
                    return RegisterInitiatingLoader(javaType);

                // lazy linking: we may not invoke user loadClass, but trusted no-user-code paths may
                // still resolve the reference eagerly (full speed direct binding)
                if ((mode & LoadMode.Load) == 0 && (mode & LoadMode.TrustedProbe) != 0)
                {
                    javaType = TryTrustedEagerLink(name, mode);
                    if (javaType != null)
                        return javaType;
                }

                // ALREADY LOADED ELSEWHERE IS NOT "NOT LOADED". Under LinkNoLoad (no Load bit, no
                // TrustedProbe) the only lookup above is this loader's own `types`, which implements
                // findLoadedClass() and by Java semantics does NOT delegate. A mod class referencing
                // java.lang.Math therefore reads UNLOADABLE even though Math is loaded by an ancestor --
                // generation 2 then manufactures a __dynamic_invokestatic that generation 1 never had, and
                // the body is rejected. Measured: 418 of ~4,900 candidates per run, every one
                // declTypeUnloadable=True, led by java.lang.Math.min/max (R278).
                //
                // This is a pure FIND against the bootstrap loader: it cannot define a class, cannot invoke
                // user loadClass, and cannot re-enter Knot -- the hazard LinkNoLoad exists for. It is
                // strictly narrower than TrustedProbe, which re-enters WITH the Load bit and is correctly
                // excluded here.
                if ((mode & LoadMode.Load) == 0 && (mode & LoadMode.TrustedProbe) == 0)
                {
                    var boot = context.ClassLoaderFactory.GetBootstrapClassLoader();
                    if (boot != null && boot != this)
                    {
                        var already = boot.FindLoadedClass(name);
                        if (already != null && !already.IsUnloadable)
                        {
                            System.Threading.Interlocked.Increment(ref NoLoadFoundInBootstrap);
                            return RegisterInitiatingLoader(already);
                        }
                    }
                }

                if (!(name.Length > 1 && name[0] == '[') && (mode & LoadMode.WarnClassNotFound) != 0 && (mode & LoadMode.TrustedProbe) == 0 || WarningLevelHigh)
                    Diagnostics.ClassNotFound(name);

                return (mode & LoadMode.MaskReturn) switch
                {
                    LoadMode.ReturnNull => null,
                    LoadMode.ReturnUnloadable => GetUnloadableJavaType(name),
                    LoadMode.ThrowClassNotFound => throw new ClassNotFoundException(name),
                    _ => throw new InvalidOperationException(),
                };
            }
            finally
            {
                Profiler.Leave("LoadClass");
            }
        }

        System.Collections.Concurrent.ConcurrentDictionary<string, RuntimeJavaType> unloadableTypes;

        /// <summary>
        /// Gets the canonical unloadable placeholder for the given name. Canonicalizing per loader
        /// matters because the verifier compares constant pool class entries by reference (e.g. the
        /// uninitialized type of a 'new' against the class of the matching invokespecial &lt;init&gt;),
        /// and distinct constant pool entries naming the same unresolved class must agree.
        /// </summary>
        RuntimeJavaType GetUnloadableJavaType(string name)
        {
            var cache = unloadableTypes;
            if (cache == null)
            {
                Interlocked.CompareExchange(ref unloadableTypes, new System.Collections.Concurrent.ConcurrentDictionary<string, RuntimeJavaType>(), null);
                cache = unloadableTypes;
            }

            if (cache.TryGetValue(name, out var tw))
                return tw;

            tw = new RuntimeUnloadableJavaType(context, name);
            return cache.GetOrAdd(name, tw);
        }

        RuntimeJavaType LoadRegisteredOrPendingClass(string name, LoadMode mode, out bool pending)
        {
            RuntimeJavaType javaType;
            pending = false;

            lock (types)
            {
                if (types.TryGetValue(name, out javaType) && javaType == null)
                {
                    if (defineClassInProgress.TryGetValue(name, out var defineThread))
                    {
                        // A link that may not load (LinkLazy, LinkNoLoad) does not wait for the definition or call it a
                        // circularity: HotSpot does not touch the class at link time at all. On the defining thread
                        // (Mixin running a plugin's Class.forName while a superclass loads) the ClassCircularityError
                        // failed an unrelated class's finish; on another thread the wait could deadlock against the
                        // definer. A load (any mode with the Load bit) keeps both, as HotSpot does.
                        if ((mode & LoadMode.Load) == 0 && (mode & LoadMode.MaskReturn) == LoadMode.ReturnUnloadable)
                        {
                            pending = true;
                            return null;
                        }

                        if (Thread.CurrentThread == defineThread)
                            throw new ClassCircularityError(name);

                        // the requested class is currently being defined by another thread, so we have to wait on that
                        while (defineClassInProgress.ContainsKey(name))
                            Monitor.Wait(types);

                        // the defineClass may have failed, so we need to use TryGetValue
                        types.TryGetValue(name, out javaType);
                    }
                }
            }

            return javaType;
        }

        /// <summary>
        /// Attempts to resolve a class reference at link time without invoking an unsolicited
        /// user-defined loadClass (lazy linking, see <see cref="LoadMode.LinkLazy"/>). Names the
        /// loader vouches for via ikvm.lang.LinkTrustPolicy load eagerly through the normal path;
        /// anything else may only resolve through the boot image, which runs no user code. Boot
        /// probe hits are deliberately not registered as initiating loads so that findLoadedClass
        /// stays faithful to what the loader actually initiated.
        /// </summary>
        RuntimeJavaType TryTrustedEagerLink(string name, LoadMode mode)
        {
#if !IMPORTER && !FIRST_PASS && !EXPORTER
            if (IsEagerLinkSafe(name))
            {
                var javaType = LoadClassImpl(name, mode | LoadMode.Load);
                if (javaType != null)
                    return RegisterInitiatingLoader(javaType);
            }
            else
            {
                var bootstrap = context.ClassLoaderFactory.GetBootstrapClassLoader();
                if (bootstrap != this)
                    return bootstrap.ProbeForLink(name);
            }
#endif
            return null;
        }

#if !IMPORTER && !FIRST_PASS && !EXPORTER

        System.Collections.Concurrent.ConcurrentDictionary<string, bool> eagerLinkSafeCache;

        /// <summary>
        /// Consults the loader's ikvm.lang.LinkTrustPolicy, if implemented; memoized per name.
        /// </summary>
        bool IsEagerLinkSafe(string name)
        {
            if (javaClassLoader is not ikvm.lang.LinkTrustPolicy policy)
                return false;

            var cache = eagerLinkSafeCache;
            if (cache == null)
            {
                Interlocked.CompareExchange(ref eagerLinkSafeCache, new System.Collections.Concurrent.ConcurrentDictionary<string, bool>(), null);
                cache = eagerLinkSafeCache;
            }

            if (cache.TryGetValue(name, out var safe))
                return safe;

            safe = policy.isEagerLinkSafe(name);
            cache.TryAdd(name, safe);
            return safe;
        }

#endif

        /// <summary>
        /// Returns the <see cref="RuntimeJavaType"/> for the given array class name.
        /// </summary>
        /// <param name="name"></param>
        /// <param name="mode"></param>
        /// <returns></returns>
        RuntimeJavaType FindOrLoadArrayClass(string name, LoadMode mode)
        {
            // calculate number of dimensions of type name
            int pos = 1;
            while (name[pos] == '[')
                if (++pos == name.Length)
                    return null; // malformed class name

            // type signature is an Object
            if (name[pos] == 'L')
            {
                // must end with ';', and not contain improper array characters
                if (name.EndsWith(";") == false || name.Length <= pos + 2 || name[pos + 1] == '[')
                    return null; // malformed class name

                var elemClass = name.Substring(pos + 1, name.Length - pos - 2);

                // it's important that we're registered as the initiating loader for the element type here
                var type = LoadClass(elemClass, mode | LoadMode.DontReturnUnloadable);
                if (type != null)
                    type = CreateArrayType(name, type, pos);

                return type;
            }

            if (name.Length != pos + 1)
                return null; // malformed class name

            // array of primitive type
            return name[pos] switch
            {
                'B' => CreateArrayType(name, context.PrimitiveJavaTypeFactory.BYTE, pos),
                'C' => CreateArrayType(name, context.PrimitiveJavaTypeFactory.CHAR, pos),
                'D' => CreateArrayType(name, context.PrimitiveJavaTypeFactory.DOUBLE, pos),
                'F' => CreateArrayType(name, context.PrimitiveJavaTypeFactory.FLOAT, pos),
                'I' => CreateArrayType(name, context.PrimitiveJavaTypeFactory.INT, pos),
                'J' => CreateArrayType(name, context.PrimitiveJavaTypeFactory.LONG, pos),
                'S' => CreateArrayType(name, context.PrimitiveJavaTypeFactory.SHORT, pos),
                'Z' => CreateArrayType(name, context.PrimitiveJavaTypeFactory.BOOLEAN, pos),
                _ => null,
            };
        }

        internal RuntimeJavaType FindOrLoadGenericClass(string name, LoadMode mode)
        {
            // we don't want to expose any failures to load any of the component types
            mode = (mode & LoadMode.MaskReturn) | LoadMode.ReturnNull;

            // we need to handle delegate methods here (for generic delegates)
            // (note that other types with manufactured inner classes such as Attribute and Enum can't be generic)
            if (name.EndsWith(RuntimeManagedJavaType.DelegateInterfaceSuffix))
            {
                var outer = FindOrLoadGenericClass(name.Substring(0, name.Length - RuntimeManagedJavaType.DelegateInterfaceSuffix.Length), mode);
                if (outer != null && outer.IsFakeTypeContainer)
                    foreach (var javaType in outer.InnerClasses)
                        if (javaType.Name == name)
                            return javaType;
            }

            // generic class name grammar:
            //
            // mangled(open_generic_type_name) "_$$$_" M(parameter_class_name) ( "_$$_" M(parameter_class_name) )* "_$$$$_"
            //
            // mangled() is the normal name mangling algorithm
            // M() is a replacement of "__" with "$$005F$$005F" followed by a replace of "." with "__"
            //
            var pos = name.IndexOf("_$$$_");
            if (pos <= 0 || !name.EndsWith("_$$$$_"))
                return null;

            var def = LoadClass(name.Substring(0, pos), mode);
            if (def == null || !def.TypeAsTBD.IsGenericTypeDefinition)
                return null;

            var type = def.TypeAsTBD;
            var typeParamNames = new List<string>();
            pos += 5;
            int start = pos;
            int nest = 0;
            for (; ; )
            {
                pos = name.IndexOf("_$$", pos);
                if (pos == -1)
                    return null;

                if (name.IndexOf("_$$_", pos, 4) == pos)
                {
                    if (nest == 0)
                    {
                        typeParamNames.Add(name.Substring(start, pos - start));
                        start = pos + 4;
                    }

                    pos += 4;
                }
                else if (name.IndexOf("_$$$_", pos, 5) == pos)
                {
                    nest++;
                    pos += 5;
                }
                else if (name.IndexOf("_$$$$_", pos, 6) == pos)
                {
                    if (nest == 0)
                    {
                        if (pos + 6 != name.Length)
                        {
                            return null;
                        }
                        typeParamNames.Add(name.Substring(start, pos - start));
                        break;
                    }
                    nest--;
                    pos += 6;
                }
                else
                {
                    pos += 3;
                }
            }

            var typeArguments = new Type[typeParamNames.Count];
            for (int i = 0; i < typeArguments.Length; i++)
            {
                var s = typeParamNames[i];
                // only do the unmangling for non-generic types (because we don't want to convert
                // the double underscores in two adjacent _$$$_ or _$$$$_ markers)
                if (s.IndexOf("_$$$_") == -1)
                {
                    s = s.Replace("__", ".");
                    s = s.Replace("$$005F$$005F", "__");
                }

                int dims = 0;
                while (s.Length > dims && s[dims] == 'A')
                    dims++;

                if (s.Length == dims)
                    return null;

                RuntimeJavaType tw;
                switch (s[dims])
                {
                    case 'L':
                        tw = LoadClass(s.Substring(dims + 1), mode);
                        if (tw == null)
                        {
                            return null;
                        }
                        tw.Finish();
                        break;
                    case 'Z':
                        tw = context.PrimitiveJavaTypeFactory.BOOLEAN;
                        break;
                    case 'B':
                        tw = context.PrimitiveJavaTypeFactory.BYTE;
                        break;
                    case 'S':
                        tw = context.PrimitiveJavaTypeFactory.SHORT;
                        break;
                    case 'C':
                        tw = context.PrimitiveJavaTypeFactory.CHAR;
                        break;
                    case 'I':
                        tw = context.PrimitiveJavaTypeFactory.INT;
                        break;
                    case 'F':
                        tw = context.PrimitiveJavaTypeFactory.FLOAT;
                        break;
                    case 'J':
                        tw = context.PrimitiveJavaTypeFactory.LONG;
                        break;
                    case 'D':
                        tw = context.PrimitiveJavaTypeFactory.DOUBLE;
                        break;
                    default:
                        return null;
                }

                if (dims > 0)
                    tw = tw.MakeArrayType(dims);

                typeArguments[i] = tw.TypeAsSignatureType;
            }

            try
            {
                type = type.MakeGenericType(typeArguments);
            }
            catch (ArgumentException)
            {
                // one of the typeArguments failed to meet the constraints
                return null;
            }

            var wrapper = context.ClassLoaderFactory.GetJavaTypeFromType(type);
            if (wrapper != null && wrapper.Name != name)
            {
                // the name specified was not in canonical form
                return null;
            }

            return wrapper;
        }

        protected virtual RuntimeJavaType LoadClassImpl(string name, LoadMode mode)
        {
            var javaType = FindOrLoadGenericClass(name, mode);
            if (javaType != null)
                return javaType;

#if !FIRST_PASS && !IMPORTER && !EXPORTER

            if ((mode & LoadMode.Load) == 0)
                return null;

            Profiler.Enter("ClassLoader.loadClass");

            try
            {
                if (JVM.TraceLoadClass)
                    Console.Error.WriteLine($"[IKVM loadClass] {name} via {javaClassLoader?.GetType().FullName ?? "<boot>"}");

                // see ByteCodeHelper.InRelinkDrain: the relink drain never calls into a Java class loader
                if (ByteCodeHelper.InRelinkDrain)
                {
                    System.Threading.Interlocked.Increment(ref LazyBodyStats.DrainLoadRefused);
                    throw new ByteCodeHelper.RelinkDrainRefusal("relink drain may not load " + name);
                }

                // invoke 'loadClass' on the associated Java class loader instance
                // this can cause a call to defineClass
                java.lang.Class c;
                ThreadLoadDepth++;
                try
                {
                    c = (java.lang.Class)ClassLoaderAccessor.InvokeLoadClassInternal(GetJavaClassLoader(), name);
                }
                finally
                {
                    ThreadLoadDepth--;
                }
                if (c == null)
                    return null;

                // map resulting reflective instance back into Java type
                var type = RuntimeJavaType.FromClass(c);
                if (type.Name != name)
                    return null;

                return type;
            }
            catch (java.lang.ClassNotFoundException x)
            {
                if ((mode & LoadMode.MaskReturn) == LoadMode.ThrowClassNotFound)
                    throw new ClassLoadingException(ikvm.runtime.Util.mapException(x), name);

                return null;
            }
            catch (global::java.lang.ThreadDeath)
            {
                throw;
            }
            catch (Exception x)
            {
                if ((mode & LoadMode.SuppressExceptions) == 0)
                    throw new ClassLoadingException(ikvm.runtime.Util.mapException(x), name);

                if (Diagnostics.IsEnabled(Diagnostic.GenericClassLoadingError))
                {
                    var cl = GetJavaClassLoader();
                    if (cl != null)
                    {
                        var sb = new ValueStringBuilder();
                        var sep = "";
                        while (cl != null)
                        {
                            sb.Append(sep);
                            sb.Append(cl.ToString());
                            sep = " -> ";
                            cl = cl.getParent();
                        }

                        Diagnostics.GenericClassLoadingError($"ClassLoader chain: {sb.ToString()}");
                    }

                    var m = ikvm.runtime.Util.mapException(x);
                    Diagnostics.GenericClassLoadingError(m.ToString() + Environment.NewLine + m.StackTrace);
                }

                return null;
            }
            finally
            {
                Profiler.Leave("ClassLoader.loadClass");
            }
#else
            return null;
#endif
        }

        /// <summary>
        /// Creates a new <see cref="RuntimeJavaType"/> representing an array type with the specified number of dimensions.
        /// </summary>
        /// <param name="name"></param>
        /// <param name="elementJavaType"></param>
        /// <param name="dimensions"></param>
        /// <returns></returns>
        static RuntimeJavaType CreateArrayType(string name, RuntimeJavaType elementJavaType, int dimensions)
        {
            Debug.Assert(new string('[', dimensions) + elementJavaType.SigName == name);
            Debug.Assert(!elementJavaType.IsUnloadable && !elementJavaType.IsVerifierType && !elementJavaType.IsArray);
            Debug.Assert(dimensions >= 1);

            return elementJavaType.ClassLoader.RegisterInitiatingLoader(new RuntimeArrayJavaType(elementJavaType.Context, elementJavaType, name));
        }

#if !IMPORTER && !EXPORTER

        /// <summary>
        /// Gets the real underlying Java class loader instance associated with this runtime class loader.
        /// </summary>
        /// <returns></returns>
        internal virtual java.lang.ClassLoader GetJavaClassLoader()
        {
#if FIRST_PASS
            throw new NotImplementedException();
#else
            return javaClassLoader;
#endif
        }
#endif

        /// <summary>
        /// Takes a Java type signature and returns an array of types representing the types of the signature arguments.
        /// </summary>
        /// <remarks>
        /// This exposes potentially unfinished types
        /// </remarks>.
        /// <param name="signature"></param>
        /// <returns></returns>
        internal Type[] ArgTypeListFromSig(string signature)
        {
            if (signature[1] == ')')
                return Type.EmptyTypes;

            var javaTypes = ArgJavaTypeListFromSig(signature, LoadMode.LoadOrThrow);
            var types = new Type[javaTypes.Length];
            for (int i = 0; i < javaTypes.Length; i++)
                types[i] = javaTypes[i].TypeAsSignatureType;

            return types;
        }

        /// <summary>
        /// 
        /// </summary>
        /// <remarks>
        /// This will ignore anything following the sig marker (so that it can be used to decode method signatures).
        /// </remarks>
        /// <param name="index"></param>
        /// <param name="signature"></param>
        /// <param name="mode"></param>
        /// <returns></returns>
        /// <exception cref="InvalidOperationException"></exception>
        RuntimeJavaType SigDecoderWrapper(ref int index, string signature, LoadMode mode)
        {
            switch (signature[index++])
            {
                case 'B':
                    return context.PrimitiveJavaTypeFactory.BYTE;
                case 'C':
                    return context.PrimitiveJavaTypeFactory.CHAR;
                case 'D':
                    return context.PrimitiveJavaTypeFactory.DOUBLE;
                case 'F':
                    return context.PrimitiveJavaTypeFactory.FLOAT;
                case 'I':
                    return context.PrimitiveJavaTypeFactory.INT;
                case 'J':
                    return context.PrimitiveJavaTypeFactory.LONG;
                case 'L':
                    {
                        int pos = index;
                        index = signature.IndexOf(';', index) + 1;
                        return LoadClass(signature.Substring(pos, index - pos - 1), mode);
                    }
                case 'S':
                    return context.PrimitiveJavaTypeFactory.SHORT;
                case 'Z':
                    return context.PrimitiveJavaTypeFactory.BOOLEAN;
                case 'V':
                    return context.PrimitiveJavaTypeFactory.VOID;
                case '[':
                    {
                        // TODO this can be optimized
                        // should be able to navigate over the original sig and pass spans

                        var array = "[";
                        while (signature[index] == '[')
                        {
                            index++;
                            array += "[";
                        }

                        switch (signature[index])
                        {
                            case 'L':
                                {
                                    var pos = index;
                                    index = signature.IndexOf(';', index) + 1;
                                    return LoadClass(array + signature.Substring(pos, index - pos), mode);
                                }
                            case 'B':
                            case 'C':
                            case 'D':
                            case 'F':
                            case 'I':
                            case 'J':
                            case 'S':
                            case 'Z':
                                return LoadClass(array + signature[index++], mode);
                            default:
                                throw new InvalidOperationException(signature.Substring(index));
                        }
                    }
                default:
                    throw new InvalidOperationException(signature.Substring(index));
            }
        }

        internal RuntimeJavaType FieldTypeWrapperFromSig(string sig, LoadMode mode)
        {
            int index = 0;
            return SigDecoderWrapper(ref index, sig, mode);
        }

        internal RuntimeJavaType RetTypeWrapperFromSig(string sig, LoadMode mode)
        {
            int index = sig.IndexOf(')') + 1;
            return SigDecoderWrapper(ref index, sig, mode);
        }

        internal RuntimeJavaType[] ArgJavaTypeListFromSig(string sig, LoadMode mode)
        {
            if (sig[1] == ')')
                return [];

            var list = new List<RuntimeJavaType>();
            for (int i = 1; sig[i] != ')';)
                list.Add(SigDecoderWrapper(ref i, sig, mode));

            return list.ToArray();
        }

#if !IMPORTER && !FIRST_PASS && !EXPORTER

        internal static object DoPrivileged(java.security.PrivilegedAction action)
        {
            // there is no security manager to grant privileges with
            return action.run();
        }

#endif

        internal void RegisterNativeLibrary(IntPtr p)
        {
            lock (this)
            {
                try
                {
                    // critical code in the finally block to avoid Thread.Abort interrupting the thread
                }
                finally
                {
                    nativeLibraries ??= new List<IntPtr>();
                    nativeLibraries.Add(p);
                }
            }
        }

        internal void UnregisterNativeLibrary(IntPtr p)
        {
            lock (this)
            {
                try
                {
                    // critical code in the finally block to avoid Thread.Abort interrupting the thread
                }
                finally
                {
                    nativeLibraries.Remove(p);
                }
            }
        }

        internal nint[] GetNativeLibraries()
        {
            lock (this)
                return nativeLibraries == null ? Array.Empty<nint>() : nativeLibraries.ToArray();
        }

#if !IMPORTER && !FIRST_PASS && !EXPORTER

        public override string ToString()
        {
            var javaClassLoader = GetJavaClassLoader();
            if (javaClassLoader == null)
                return "null";
            else
                return string.Format("{0}@{1:X}", Context.ClassLoaderFactory.GetJavaTypeFromType(javaClassLoader.GetType()).Name, javaClassLoader.GetHashCode());
        }

#endif

        internal virtual bool InternalsVisibleToImpl(RuntimeJavaType wrapper, RuntimeJavaType friend)
        {
            Debug.Assert(wrapper.ClassLoader == this);
            return this == friend.ClassLoader;
        }

#if !IMPORTER && !EXPORTER

        // this method is used by IKVM.Runtime.JNI
        internal static RuntimeClassLoader FromCallerID(ikvm.@internal.CallerID callerID)
        {
#if FIRST_PASS
            return null;
#else
            return JVM.Context.ClassLoaderFactory.GetClassLoaderWrapper(callerID.getCallerClassLoader());
#endif
        }

#endif

        internal void CheckPackageAccess(RuntimeJavaType tw, ProtectionDomain pd)
        {
#if !IMPORTER && !FIRST_PASS && !EXPORTER
            if (javaClassLoader != null)
                ClassLoaderAccessor.InvokeCheckPackageAccess(javaClassLoader, tw.ClassObject, pd);
#endif
        }

#if !EXPORTER

        internal ClassFileParseOptions ClassFileParseOptions
        {
            get
            {
#if IMPORTER
                var cfp = ClassFileParseOptions.LocalVariableTable | ClassFileParseOptions.StaticImport;
                if (EmitStackTraceInfo)
                    cfp |= ClassFileParseOptions.LineNumberTable;
                if (context.ClassLoaderFactory.bootstrapClassLoader is ImportClassLoader)
                    cfp |= ClassFileParseOptions.TrustedAnnotations;
                if (RemoveAsserts)
                    cfp |= ClassFileParseOptions.RemoveAssertions;
                return cfp;
#else
                var cfp = ClassFileParseOptions.LineNumberTable;
                if (EmitSymbols)
                    cfp |= ClassFileParseOptions.LocalVariableTable;
                if (RelaxedClassNameValidation)
                    cfp |= ClassFileParseOptions.RelaxedClassNameValidation;
                if (this == Context.ClassLoaderFactory.bootstrapClassLoader)
                    cfp |= ClassFileParseOptions.TrustedAnnotations;

                return cfp;
#endif
            }
        }

#endif

        internal virtual bool WarningLevelHigh
        {
            get { return false; }
        }

        internal virtual bool NoParameterReflection
        {
            get { return false; }
        }

    }

}
