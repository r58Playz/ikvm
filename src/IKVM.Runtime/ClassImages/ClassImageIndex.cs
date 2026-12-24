using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace IKVM.Runtime
{

    /// <summary>
    /// The table a class image carries of the class files it was compiled from: a class's name to a 128-bit hash of its bytes and
    /// one of what they say (<see cref="ClassFileMeaning"/>), and which other classes each one refers to. It is an open-addressed hash table with no strings in it, so that attaching
    /// an image of ten thousand classes allocates nothing per class. It is a file of its own beside the assembly, whose name
    /// ends in .classes: what a loader can use of an image is known before the assembly is loaded. Written by ikvmc, read
    /// by <see cref="ClassImageFile"/>.
    ///
    /// After the header and the entries come the keys of the classes of other assemblies the image's refer to, then, for each
    /// entry in order, a count and the ids it refers to, ascending, each as a variable-length difference from the one before.
    /// An id is the number of an entry, or past those the number of another assembly's class. Last come the names of the
    /// assemblies the image was compiled against.
    /// </summary>
    static class ClassImageIndex
    {

        internal const string Extension = ".classes";

        const uint Magic = 0x584D4943; // "CIMX"
        const int Version = 4;
        const int HeaderSize = 24;
        const int EntrySize = 40;

        /// <summary>
        /// MurmurHash3_x64_128. It identifies a class file; it is not a defence against one made to collide, which could
        /// only stand in for a class of the image its own jar was compiled to.
        /// </summary>
        internal static (ulong, ulong) Hash(ReadOnlySpan<byte> data)
        {
            const ulong c1 = 0x87c37b91114253d5UL, c2 = 0x4cf5ad432745937fUL;
            ulong h1 = 0, h2 = 0;
            var length = data.Length;

            while (data.Length >= 16)
            {
                h1 ^= Rotate(BinaryPrimitives.ReadUInt64LittleEndian(data) * c1, 31) * c2;
                h1 = (Rotate(h1, 27) + h2) * 5 + 0x52dce729;
                h2 ^= Rotate(BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(8)) * c2, 33) * c1;
                h2 = (Rotate(h2, 31) + h1) * 5 + 0x38495ab5;
                data = data.Slice(16);
            }

            if (data.Length > 0)
            {
                Span<byte> tail = stackalloc byte[16];
                tail.Clear();
                data.CopyTo(tail);
                h2 ^= Rotate(BinaryPrimitives.ReadUInt64LittleEndian(tail.Slice(8)) * c2, 33) * c1;
                h1 ^= Rotate(BinaryPrimitives.ReadUInt64LittleEndian(tail) * c1, 31) * c2;
            }

            h1 ^= (ulong)length;
            h2 ^= (ulong)length;
            h1 += h2;
            h2 += h1;
            h1 = Mix(h1);
            h2 = Mix(h2);
            h1 += h2;
            h2 += h1;
            return (h1, h2);

            static ulong Rotate(ulong k, int n) => (k << n) | (k >> (64 - n));

            static ulong Mix(ulong k)
            {
                k = (k ^ (k >> 33)) * 0xff51afd7ed558ccdUL;
                k = (k ^ (k >> 33)) * 0xc4ceb9fe1a85ec53UL;
                return k ^ (k >> 33);
            }
        }

        /// <summary>
        /// The key of a class name. Zero marks a free entry of the table.
        /// </summary>
        internal static ulong Key(string name)
        {
            var (a, b) = Hash(Encoding.UTF8.GetBytes(name));
            return (a ^ b) is var k && k != 0 ? k : 1;
        }

        /// <summary>
        /// The binary names of the classes a class file refers to: its class constants and the types in its descriptors. What
        /// it is compiled to names the types of no others, except as a supertype's member does.
        /// </summary>
        internal static HashSet<string> GetReferences(ReadOnlySpan<byte> classFile)
        {
            var names = new HashSet<string>();
            var utf8 = new Dictionary<int, string>();
            var classes = new List<int>();
            var count = BinaryPrimitives.ReadUInt16BigEndian(classFile.Slice(8));
            var pos = 10;
            for (var i = 1; i < count; i++)
            {
                switch (classFile[pos])
                {
                    case 1:
                        var length = BinaryPrimitives.ReadUInt16BigEndian(classFile.Slice(pos + 1));
                        utf8[i] = Encoding.UTF8.GetString(classFile.Slice(pos + 3, length).ToArray());
                        pos += 3 + length;
                        break;
                    case 7:
                        classes.Add(BinaryPrimitives.ReadUInt16BigEndian(classFile.Slice(pos + 1)));
                        pos += 3;
                        break;
                    case 8 or 16 or 19 or 20:
                        pos += 3;
                        break;
                    case 15:
                        pos += 4;
                        break;
                    case 5 or 6:
                        pos += 9;
                        i++;
                        break;
                    default:
                        pos += 5;
                        break;
                }
            }

            foreach (var i in classes)
                if (utf8.TryGetValue(i, out var name) && name.StartsWith("[") == false)
                    names.Add(name.Replace('/', '.'));

            foreach (var s in utf8.Values)
                if (s.Length > 2 && s[0] is '(' or '[' or 'L')
                    for (int from = 0, l, end; (l = s.IndexOf('L', from)) >= 0 && (end = s.IndexOf(';', l)) > l; from = end + 1)
                        names.Add(s.Substring(l + 1, end - l - 1).Replace('/', '.'));

            return names;
        }

        /// <summary>
        /// Writes the table of the given classes: name to the hashes of the class file and the classes it refers to; and the names
        /// of the assemblies they were compiled against.
        /// </summary>
        internal static byte[] Write(IReadOnlyDictionary<string, ((ulong, ulong) Hash, (ulong, ulong) Meaning, HashSet<string> References)> classes, IReadOnlyCollection<string> assemblies)
        {
            var slots = 16;
            while (slots < classes.Count * 2)
                slots *= 2;

            var entries = new byte[slots * EntrySize];
            var ids = new Dictionary<string, int>();
            var bySlot = new HashSet<string>[slots];
            foreach (var kv in classes)
            {
                var key = Key(kv.Key);
                for (var i = (int)(key & (ulong)(slots - 1)); ; i = (i + 1) & (slots - 1))
                {
                    var entry = entries.AsSpan(i * EntrySize, EntrySize);
                    var used = BinaryPrimitives.ReadUInt64LittleEndian(entry);
                    if (used == key)
                        throw new InvalidDataException($"The names of two classes of a class image have the same key, one of them {kv.Key}.");
                    if (used != 0)
                        continue;

                    BinaryPrimitives.WriteUInt64LittleEndian(entry, key);
                    BinaryPrimitives.WriteUInt64LittleEndian(entry.Slice(8), kv.Value.Hash.Item1);
                    BinaryPrimitives.WriteUInt64LittleEndian(entry.Slice(16), kv.Value.Hash.Item2);
                    BinaryPrimitives.WriteUInt64LittleEndian(entry.Slice(24), kv.Value.Meaning.Item1);
                    BinaryPrimitives.WriteUInt64LittleEndian(entry.Slice(32), kv.Value.Meaning.Item2);
                    ids.Add(kv.Key, i);
                    bySlot[i] = kv.Value.References;
                    break;
                }
            }

            var others = new List<string>();
            var references = new MemoryStream();
            foreach (var names in bySlot)
            {
                var refs = new SortedSet<int>();
                foreach (var name in names ?? new HashSet<string>())
                {
                    // no loader changes the class library's classes
                    if (name.StartsWith("java."))
                        continue;

                    if (ids.TryGetValue(name, out var id) == false)
                    {
                        ids.Add(name, id = slots + others.Count);
                        others.Add(name);
                    }

                    refs.Add(id);
                }

                WriteNumber(refs.Count);
                var last = 0;
                foreach (var id in refs)
                {
                    WriteNumber(id - last);
                    last = id;
                }
            }

            var assemblyNames = HeaderSize + entries.Length + others.Count * 8 + (int)references.Length;
            foreach (var assembly in assemblies)
            {
                var name = Encoding.UTF8.GetBytes(assembly);
                WriteNumber(name.Length);
                references.Write(name, 0, name.Length);
            }

            var table = new byte[HeaderSize + entries.Length + others.Count * 8 + references.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(table, Magic);
            BinaryPrimitives.WriteInt32LittleEndian(table.AsSpan(4), Version);
            BinaryPrimitives.WriteInt32LittleEndian(table.AsSpan(8), classes.Count);
            BinaryPrimitives.WriteInt32LittleEndian(table.AsSpan(12), slots);
            BinaryPrimitives.WriteInt32LittleEndian(table.AsSpan(16), others.Count);
            BinaryPrimitives.WriteInt32LittleEndian(table.AsSpan(20), assemblyNames);
            entries.CopyTo(table, HeaderSize);
            for (var i = 0; i < others.Count; i++)
                BinaryPrimitives.WriteUInt64LittleEndian(table.AsSpan(HeaderSize + entries.Length + i * 8), Key(others[i]));
            references.ToArray().CopyTo(table, HeaderSize + entries.Length + others.Count * 8);
            return table;

            void WriteNumber(int value)
            {
                for (; value >= 0x80; value >>= 7)
                    references.WriteByte((byte)(value | 0x80));
                references.WriteByte((byte)value);
            }
        }

        /// <summary>
        /// The number of classes in the table, or -1 if it is not one this version reads.
        /// </summary>
        internal static int GetCount(ReadOnlySpan<byte> table)
        {
            if (table.Length < HeaderSize || BinaryPrimitives.ReadUInt32LittleEndian(table) != Magic || BinaryPrimitives.ReadInt32LittleEndian(table.Slice(4)) != Version)
                return -1;

            var slots = BinaryPrimitives.ReadInt32LittleEndian(table.Slice(12));
            if (slots < 16 || (slots & (slots - 1)) != 0 || table.Length < HeaderSize + (long)slots * EntrySize + BinaryPrimitives.ReadInt32LittleEndian(table.Slice(16)) * 8L)
                return -1;

            return BinaryPrimitives.ReadInt32LittleEndian(table.Slice(8));
        }

        /// <summary>
        /// The names of the assemblies the image was compiled against.
        /// </summary>
        internal static List<string> GetAssemblies(ReadOnlySpan<byte> table)
        {
            var names = new List<string>();
            for (var pos = BinaryPrimitives.ReadInt32LittleEndian(table.Slice(20)); pos < table.Length; )
            {
                var length = ReadNumber(table, ref pos);
                names.Add(Encoding.UTF8.GetString(table.Slice(pos, length).ToArray()));
                pos += length;
            }

            return names;
        }

        /// <summary>
        /// Finds the hash of the class file the image's class of the given name was compiled from.
        /// </summary>
        internal static bool TryGet(ReadOnlySpan<byte> table, string name, out (ulong, ulong) hash)
        {
            if (FindEntry(table, Key(name)) is var i && i >= 0)
            {
                var entry = table.Slice(HeaderSize + i * EntrySize, EntrySize);
                hash = (BinaryPrimitives.ReadUInt64LittleEndian(entry.Slice(8)), BinaryPrimitives.ReadUInt64LittleEndian(entry.Slice(16)));
                return true;
            }

            hash = default;
            return false;
        }

        /// <summary>
        /// Whether a class file of other bytes says the same as the one the image's class of that name was compiled from.
        /// </summary>
        internal static bool MeansTheSame(ReadOnlySpan<byte> table, string name, ReadOnlySpan<byte> classFile)
        {
            if (FindEntry(table, Key(name)) is var i && i < 0)
                return false;

            var entry = table.Slice(HeaderSize + i * EntrySize, EntrySize);
            var (a, b) = ClassFileMeaning.Hash(classFile);
            return (a | b) != 0 && a == BinaryPrimitives.ReadUInt64LittleEndian(entry.Slice(24)) && b == BinaryPrimitives.ReadUInt64LittleEndian(entry.Slice(32));
        }

        internal static bool Contains(ReadOnlySpan<byte> table, ulong key) => FindEntry(table, key) >= 0;

        static int FindEntry(ReadOnlySpan<byte> table, ulong key)
        {
            var slots = BinaryPrimitives.ReadInt32LittleEndian(table.Slice(12));
            for (var i = (int)(key & (ulong)(slots - 1)); ; i = (i + 1) & (slots - 1))
            {
                var used = BinaryPrimitives.ReadUInt64LittleEndian(table.Slice(HeaderSize + i * EntrySize));
                if (used == key)
                    return i;
                if (used == 0)
                    return -1;
            }
        }

        /// <summary>
        /// Adds the keys of the image's classes to the given set.
        /// </summary>
        internal static void AddKeys(ReadOnlySpan<byte> table, HashSet<ulong> keys)
        {
            var slots = BinaryPrimitives.ReadInt32LittleEndian(table.Slice(12));
            for (var i = 0; i < slots; i++)
                if (BinaryPrimitives.ReadUInt64LittleEndian(table.Slice(HeaderSize + i * EntrySize)) is var key && key != 0)
                    keys.Add(key);
        }

        /// <summary>
        /// Adds to the given set, of class keys, the keys of the image's classes that refer to one in it, directly or through
        /// others. Reads the whole table.
        /// </summary>
        internal static void AddReferrers(ReadOnlySpan<byte> table, HashSet<ulong> keys)
        {
            var slots = BinaryPrimitives.ReadInt32LittleEndian(table.Slice(12));
            var others = BinaryPrimitives.ReadInt32LittleEndian(table.Slice(16));
            var marked = new bool[slots + others];
            var any = false;
            for (var i = 0; i < marked.Length; i++)
                any |= marked[i] = keys.Contains(BinaryPrimitives.ReadUInt64LittleEndian(table.Slice(i < slots ? HeaderSize + i * EntrySize : HeaderSize + slots * EntrySize + (i - slots) * 8)));

            while (any)
            {
                any = false;
                var pos = HeaderSize + slots * EntrySize + others * 8;
                for (var i = 0; i < slots; i++)
                {
                    var hit = false;
                    var id = 0;
                    for (var n = ReadNumber(table, ref pos); n > 0; n--)
                        hit |= marked[id += ReadNumber(table, ref pos)];

                    if (hit && marked[i] == false)
                    {
                        any = marked[i] = true;
                        keys.Add(BinaryPrimitives.ReadUInt64LittleEndian(table.Slice(HeaderSize + i * EntrySize)));
                    }
                }
            }
        }

        static int ReadNumber(ReadOnlySpan<byte> table, ref int pos)
        {
            int value = 0, shift = 0, b;
            do
            {
                b = table[pos++];
                value |= (b & 0x7F) << shift;
                shift += 7;
            }
            while (b >= 0x80);
            return value;
        }

        /// <summary>
        /// Follows the references between an image's classes, each class once, to the classes of other assemblies they come to.
        /// </summary>
        internal sealed class Walk
        {

            readonly int[] positions;
            readonly bool[] reached;
            readonly Stack<int> left = new();

            internal Walk(ReadOnlySpan<byte> table)
            {
                var slots = BinaryPrimitives.ReadInt32LittleEndian(table.Slice(12));
                var others = BinaryPrimitives.ReadInt32LittleEndian(table.Slice(16));
                reached = new bool[slots + others];
                positions = new int[slots];
                var pos = HeaderSize + slots * EntrySize + others * 8;
                for (var i = 0; i < slots; i++)
                {
                    positions[i] = pos;
                    for (var n = ReadNumber(table, ref pos); n > 0; n--)
                        ReadNumber(table, ref pos);
                }
            }

            /// <summary>
            /// Adds to <paramref name="others"/> the keys of other assemblies' classes which the class of the given key, or one it
            /// refers to, directly or through others, refers to, and which no earlier call came to.
            /// </summary>
            internal void From(ReadOnlySpan<byte> table, ulong key, List<ulong> others)
            {
                var slots = positions.Length;
                if (FindEntry(table, key) is var at && (at < 0 || reached[at]))
                    return;

                reached[at] = true;
                left.Push(at);
                while (left.Count > 0)
                {
                    var pos = positions[left.Pop()];
                    var id = 0;
                    for (var n = ReadNumber(table, ref pos); n > 0; n--)
                    {
                        id += ReadNumber(table, ref pos);
                        if (reached[id])
                            continue;

                        reached[id] = true;
                        if (id < slots)
                            left.Push(id);
                        else
                            others.Add(BinaryPrimitives.ReadUInt64LittleEndian(table.Slice(HeaderSize + slots * EntrySize + (id - slots) * 8)));
                    }
                }
            }

        }

    }

}
