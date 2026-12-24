#if !IMPORTER && !EXPORTER && !FIRST_PASS

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

namespace IKVM.Runtime
{

    /// <summary>
    /// An assembly of compiled classes that one class loader defines as its own. When the loader defines a class whose
    /// bytes are the ones the image's class was compiled from (<see cref="ClassImageIndex"/>), the class is the image's
    /// type and nothing is translated. To Java it is an ordinary class of that loader: the loader's own loadClass decided
    /// to define it, so what it delegates, transforms and orders is unchanged. A second loader that defines the same classes
    /// loads the assembly again: its classes are others.
    ///
    /// Compiled code names other types of its image directly, so a type can be reached before the loader defined its class.
    /// It is DECLARED then: it has its <see cref="RuntimeJavaType"/>, which links like any other, but the loader does not
    /// have it (findLoadedClass) and no Java code runs. The class is loaded through the loader when Java could tell, at its
    /// java.lang.Class (<see cref="EnsureDefined"/>).
    ///
    /// It differs from an ikvmc assembly used as a library (<see cref="RuntimeAssemblyClassLoader"/>), whose classes belong
    /// to a loader of the assembly's own and are found by name.
    /// </summary>
    sealed class ClassImage
    {

        static readonly ConditionalWeakTable<Assembly, ClassImage> images = new();
        static int any;

        // [IKVM classimage] at the title: classes defined from an image; names an image does not have; classes translated since
        // their loader changes them or one they refer to; bytes that differ though the loader did not say so, and those of them
        // whose referrers were in use already; types declared; classes loaded because Java asked for a declared type's Class;
        // classes defined on the loader's word, without their bytes
        internal static int Defined;
        internal static int Missing;
        internal static int Excluded;
        internal static int Different;
        internal static int Rewritten;
        internal static int Conflicts;
        internal static int Declared;
        internal static int LoadedForClass;
        internal static int Trusted;

        readonly RuntimeContext context;
        readonly RuntimeAssemblyClassLoader types;
        readonly ConcurrentDictionary<Type, RuntimeManagedByteCodeJavaType> classes = new();
        volatile HashSet<ulong> excluded;

        // the references followed so far, from the classes the loader defined
        ClassImageIndex.Walk walk;

        internal ClassImageFile File { get; }

        internal Assembly Assembly { get; }

        /// <summary>
        /// The loader whose classes the image's types are.
        /// </summary>
        internal RuntimeClassLoader Loader { get; }

        /// <summary>
        /// Whether its classes have the loader define them before they are initialized (ikvmc -classimageloads).
        /// </summary>
        internal bool LoadsClasses { get; }

        ReadOnlySpan<byte> Table => File.Table;

        internal ClassImage(ClassImageFile file, RuntimeClassLoader loader, Assembly assembly)
        {
            context = loader.Context;
            File = file;
            Loader = loader;
            Assembly = assembly;
            LoadsClasses = assembly.IsDefined(typeof(IKVM.Attributes.VerifierLoadsAttribute), false);
            types = context.AssemblyClassLoaderFactory.FromAssembly(assembly);

            // the classes the loader makes of other bytes are not the image's, nor are those it has defined already, or found through
            // another loader, unless the image was compiled with those very types
            var keys = new HashSet<ulong>();
            foreach (var name in loader.GetImageAnswers(file.Name).Changed ?? Array.Empty<string>())
                keys.Add(ClassImageIndex.Key(name));
            loader.AddClassKeys(keys, x => (x is RuntimeManagedByteCodeJavaType { } found && IsCompiledWith(found.TypeAsBaseType.Assembly)) == false);
            // a class it was not compiled with it names by name, and finds as Java would
            keys.RemoveWhere(x => ClassImageIndex.Contains(Table, x) == false && Array.Exists(file.References, y => ClassImageIndex.Contains(y.Table, x)) == false);
            Exclude(keys);

            images.Add(assembly, this);
            Volatile.Write(ref any, 1);
            if (PrintTranslated)
                Console.WriteLine($"[IKVM classimage] {file.Name} for {loader}, {excluded?.Count ?? 0} classes excluded");
        }

        /// <summary>
        /// Whether the assembly's types are the ones the image names and its loader finds.
        /// </summary>
        bool IsCompiledWith(Assembly assembly)
        {
            return File.CompiledWith.Contains(assembly.GetName().Name) && (FromAssembly(assembly) is not { } image || image.Loader == Loader.GetImageAnswers(image.File.Name).Loader);
        }

        /// <summary>
        /// Leaves the given classes, by key, and every class of the image that refers to them to be translated: a compiled
        /// class names the types it was compiled with. The keys kept are of the image's own classes: those that refer to it
        /// go by them (<see cref="Settle"/>).
        /// </summary>
        void Exclude(HashSet<ulong> keys)
        {
            if (keys.Count == 0)
                return;

            if (excluded is { } set)
                keys.UnionWith(set);
            ClassImageIndex.AddReferrers(Table, keys);
            keys.RemoveWhere(x => ClassImageIndex.Contains(Table, x) == false);
            excluded = keys;
        }

        /// <summary>
        /// The class of the given key is about to be used. Its code, and that of the classes it refers to, directly or through
        /// others, names the types of the images it was compiled against: those are loaded for the loaders whose classes they are, and
        /// the classes for which they are not the right ones are left to be translated. Runs no Java code.
        /// </summary>
        void Settle(IEnumerable<ulong> classes)
        {
            lock (this)
            {
                if (File.References.Length == 0)
                    return;

                var others = new List<ulong>();
                walk ??= new(Table);
                foreach (var key in classes)
                    walk.From(Table, key, others);
                if (others.Count == 0)
                    return;

                HashSet<ulong> keys = null;
                foreach (var file in File.References)
                {
                    var used = others.FindAll(x => ClassImageIndex.Contains(file.Table, x));
                    if (used.Count == 0)
                        continue;

                    if (Loader.GetImageAnswers(file.Name).Loader.LoadImage(file) is { } reference)
                    {
                        reference.Settle(used);
                        if (reference.excluded is { } set)
                            (keys ??= new()).UnionWith(set);
                    }
                    else
                    {
                        ClassImageIndex.AddKeys(file.Table, keys ??= new());
                    }
                }

                if (keys != null)
                {
                    // of a class it has itself, the image was compiled with its own
                    keys.RemoveWhere(x => ClassImageIndex.Contains(Table, x));
                    var before = excluded?.Count ?? 0;
                    Exclude(keys);
                    if (PrintTranslated && excluded is { } now && now.Count != before)
                        Console.WriteLine($"[IKVM classimage] {File.Name} for {Loader}: {before} -> {now.Count} classes excluded, after {string.Join(", ", Array.ConvertAll(Array.FindAll(File.References, x => others.Exists(y => ClassImageIndex.Contains(x.Table, y))), x => x.Name))}");
                }
            }
        }

        /// <summary>
        /// The image the assembly is, or null.
        /// </summary>
        internal static ClassImage FromAssembly(Assembly assembly)
        {
            return Volatile.Read(ref any) != 0 && images.TryGetValue(assembly, out var image) ? image : null;
        }

        /// <summary>
        /// The image's type for a class the loader is defining, if it was compiled from these bytes, or from ones that say the same
        /// (<see cref="ClassFileMeaning"/>). No bytes at all are the loader's word that they would be (<see cref="ClassImages"/>).
        /// </summary>
        internal RuntimeManagedByteCodeJavaType Find(string name, byte[] bytes)
        {
            if (ClassImageIndex.TryGet(Table, name, out var hash) == false)
            {
                Interlocked.Increment(ref Missing);
                return null;
            }

            var key = ClassImageIndex.Key(name);
            Settle([key]);
            if (excluded is { } set && set.Contains(key))
            {
                Interlocked.Increment(ref Excluded);
                return null;
            }

            if (bytes.Length == 0)
                Interlocked.Increment(ref Trusted);
            else if (hash != ClassImageIndex.Hash(bytes))
            {
                if (ClassImageIndex.MeansTheSame(Table, name, bytes) == false)
                {
                    NoteDifferent(name);
                    return null;
                }

                Interlocked.Increment(ref Rewritten);
            }

            return FindType(name);
        }

        /// <summary>
        /// Whether the image has a class of that name, if perhaps not one for the loader.
        /// </summary>
        internal bool Contains(string name) => ClassImageIndex.TryGet(Table, name, out _);

        /// <summary>
        /// Whether the loader could define the class as the image's.
        /// </summary>
        internal bool Has(string name)
        {
            if (ClassImageIndex.TryGet(Table, name, out _) == false)
                return false;

            var key = ClassImageIndex.Key(name);
            Settle([key]);
            return (excluded is not { } set || set.Contains(key) == false) && FindType(name) != null;
        }

        RuntimeManagedByteCodeJavaType FindType(string name)
        {
            if (types.FindJavaType(name) is { } type)
                return GetJavaType(type);

            // the file is not what its table says
            if (Interlocked.Exchange(ref damaged, 1) == 0)
                context.ClassLoaderFactory.GetBootstrapClassLoader().Diagnostics.GenericRuntimeError($"Class image {File.Name} does not have {name}, though its table does. Its classes are translated where it does not have them.");
            return null;
        }

        int damaged;

        /// <summary>
        /// The loader defines a class of other bytes and had not said it would (ClassImagePolicy.changedClasses). The classes
        /// that refer to it are translated from here on; one that is in use already names the image's type, and keeps it.
        /// </summary>
        void NoteDifferent(string name)
        {
            lock (this)
                Exclude([ClassImageIndex.Key(name)]);

            foreach (var kv in classes)
            {
                if (excluded.Contains(ClassImageIndex.Key(kv.Value.Name)))
                {
                    NoteConflict(name);
                    context.ClassLoaderFactory.GetBootstrapClassLoader().Diagnostics.GenericRuntimeError($"Class image {Assembly.GetName().Name}: {name} is not the class it was compiled with, and {kv.Value.Name} is in use.");
                    break;
                }
            }

            Interlocked.Increment(ref Different);
        }

        void NoteConflict(string name)
        {
            Interlocked.Increment(ref Conflicts);
            Loader.NoteImageConflict(File.Name, name);
        }

        /// <summary>
        /// IKVM_CLASS_IMAGE_PRINT=1: each class such a loader defines that no image had, as it was defined (transformed), for a tool
        /// that compiles an image of them: IKVM_CLASS, a number, the piece, how many pieces, the text. The text is the class, its
        /// loader, where it is from and its bytes in base64.
        /// </summary>
        internal static readonly bool PrintTranslated = Environment.GetEnvironmentVariable("IKVM_CLASS_IMAGE_PRINT") == "1";
        static int printed;

        internal static void Print(string name, byte[] bytes, object loader, object location)
        {
            const int Piece = 60000;
            var text = $"{name}\t{loader.GetType().FullName}\t{location}\t{Convert.ToBase64String(bytes)}";
            var id = Interlocked.Increment(ref printed);
            var pieces = (text.Length + Piece - 1) / Piece;
            using var output = Console.OpenStandardOutput();
            for (int i = 0; i < pieces; i++)
            {
                // a line in one write: Console.WriteLine's reach the console in parts, between which other threads' lines get
                var line = System.Text.Encoding.UTF8.GetBytes($"IKVM_CLASS\t{id}\t{i}\t{pieces}\t{text.Substring(i * Piece, Math.Min(Piece, text.Length - i * Piece))}\n");
                output.Write(line, 0, line.Length);
            }
        }

        /// <summary>
        /// The Java type of one of the image's types, or null for one that is not a class to Java.
        /// </summary>
        internal RuntimeManagedByteCodeJavaType GetJavaType(Type type)
        {
            if (classes.TryGetValue(type, out var javaType))
                return javaType;

            var name = types.GetJavaTypeName(type);
            if (name == null)
                return null;

            var declared = new RuntimeManagedByteCodeJavaType(context, name, type, this);
            javaType = classes.GetOrAdd(type, declared);
            if (javaType == declared)
                Interlocked.Increment(ref Declared);

            return javaType;
        }

        /// <summary>
        /// Loads the class of a declared type through its loader, as resolving a reference to it would.
        /// </summary>
        internal void EnsureDefined(RuntimeManagedByteCodeJavaType javaType)
        {
            // the drain may not call a Java class loader (R514)
            if (ByteCodeHelper.InRelinkDrain)
                throw new ByteCodeHelper.RelinkDrainRefusal($"relink drain may not load {javaType.Name}");

            Interlocked.Increment(ref LoadedForClass);
            if (Loader.LoadClassByName(javaType.Name) != javaType)
            {
                NoteConflict(javaType.Name);
                throw new LinkageError($"{javaType.Name} is not the class {Assembly.GetName().Name} was compiled with");
            }
        }

    }

}

#endif
