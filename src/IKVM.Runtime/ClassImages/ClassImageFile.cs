#if !IMPORTER && !EXPORTER && !FIRST_PASS

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;

namespace IKVM.Runtime
{

    /// <summary>
    /// The file of a class image: what can be known of it without loading the assembly. Each class loader that defines classes
    /// from it loads the assembly for itself (<see cref="ClassImage"/>).
    /// </summary>
    sealed class ClassImageFile
    {

        static readonly ConcurrentDictionary<string, ClassImageFile> files = new();

        /// <summary>
        /// The name of the image, which is its assembly's.
        /// </summary>
        internal string Name { get; }

        internal string Path { get; }

        /// <summary>
        /// The table of its classes (<see cref="ClassImageIndex"/>).
        /// </summary>
        internal byte[] Table { get; }

        /// <summary>
        /// The images it was compiled against.
        /// </summary>
        internal ClassImageFile[] References { get; }

        /// <summary>
        /// The names of all the assemblies it was compiled against.
        /// </summary>
        internal HashSet<string> CompiledWith { get; }

        ClassImageFile(string name, string path, byte[] table, HashSet<string> compiledWith, ClassImageFile[] references)
        {
            Name = name;
            Path = path;
            Table = table;
            CompiledWith = compiledWith;
            References = references;
        }

        /// <summary>
        /// The image of the given name, or null if it was not opened.
        /// </summary>
        internal static ClassImageFile Find(string name) => files.TryGetValue(name, out var file) ? file : null;

        /// <summary>
        /// Opens the image of the given name, after those it was compiled against, or returns null if the policy has none. Call it
        /// with no lock held: the policy may run Java code.
        /// </summary>
        internal static ClassImageFile Open(ikvm.lang.ClassImagePolicy policy, string name)
        {
            if (Find(name) is { } known)
                return known;
            if (policy.openImage(name) is not { } path)
                return null;

            var table = File.ReadAllBytes(System.IO.Path.ChangeExtension(path, ClassImageIndex.Extension));
            if (ClassImageIndex.GetCount(table) < 0)
                throw new InvalidDataException($"{name} is a class image of another version.");

            var references = new List<ClassImageFile>();
            var assemblies = ClassImageIndex.GetAssemblies(table);
            foreach (var assembly in assemblies)
                if (Open(policy, assembly) is { } reference)
                    references.Add(reference);

            return files.GetOrAdd(name, new ClassImageFile(name, path, table, new(assemblies), references.ToArray()));
        }

        /// <summary>
        /// The image and those it was compiled against, directly or through others.
        /// </summary>
        internal List<ClassImageFile> WithReferences()
        {
            var all = new List<ClassImageFile>() { this };
            for (int i = 0; i < all.Count; i++)
                foreach (var reference in all[i].References)
                    if (all.Contains(reference) == false)
                        all.Add(reference);
            return all;
        }

    }

}

#endif
