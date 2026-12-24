using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;

namespace IKVM.Runtime
{

    /// <summary>
    /// What a class file says, whatever the way it was written: two that differ only in the order of their constants, members and
    /// attributes, in how an instruction is encoded or in what they keep for a debugger (line numbers, the names of locals) come
    /// to the same text. A tool that reads a class and writes it again, though it changes nothing in it, leaves such a
    /// difference, and a class loader that transforms its classes may have more or fewer of those from one time to the next.
    ///
    /// The stack map frames are left out, which follow from the code, and so are the attributes no JVM knows and the annotations
    /// that are not visible at run time.
    /// </summary>
    ref struct ClassFileMeaning
    {

        /// <summary>
        /// The hash of what the class file says, or zeros if it is not one that can be read, which is the same as no other.
        /// </summary>
        internal static (ulong, ulong) Hash(ReadOnlySpan<byte> classFile)
        {
            try
            {
                var meaning = new ClassFileMeaning(classFile);
                meaning.Class();
                return ClassImageIndex.Hash(meaning.text.GetBuffer().AsSpan(0, (int)meaning.text.Length));
            }
            catch (Exception e) when (e is InvalidDataException or IndexOutOfRangeException or ArgumentException or OverflowException)
            {
                return default;
            }
        }

        readonly ReadOnlySpan<byte> data;
        readonly int[] constants; // where each is
        int pos;
        int bootstrapMethods; // where that attribute's are, or 0
        int depth; // of constants in constants
        MemoryStream text;

        ClassFileMeaning(ReadOnlySpan<byte> data)
        {
            this.data = data;
            text = new MemoryStream(data.Length * 2);
            pos = 8;
            bootstrapMethods = 0;
            depth = 0;
            constants = new int[BinaryPrimitives.ReadUInt16BigEndian(data.Slice(8))];
            pos += 2;
            for (var i = 1; i < constants.Length; i++)
            {
                constants[i] = pos;
                var tag = data[pos];
                pos += tag switch
                {
                    1 => 3 + BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos + 1)),
                    7 or 8 or 16 or 19 or 20 => 3,
                    15 => 4,
                    5 or 6 => 9,
                    3 or 4 or 9 or 10 or 11 or 12 or 17 or 18 => 5,
                    _ => throw new InvalidDataException(),
                };
                if (tag is 5 or 6)
                    i++;
            }
        }

        int U1() => data[pos++];

        int U2()
        {
            var value = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos));
            pos += 2;
            return value;
        }

        int S4()
        {
            var value = BinaryPrimitives.ReadInt32BigEndian(data.Slice(pos));
            pos += 4;
            return value;
        }

        // not pos += U2 (), which adds to where pos was before
        void Skip(int length) => pos += length;

        readonly void Write(int value)
        {
            text.WriteByte((byte)(value >> 24));
            text.WriteByte((byte)(value >> 16));
            text.WriteByte((byte)(value >> 8));
            text.WriteByte((byte)value);
        }

        readonly void Write(ReadOnlySpan<byte> bytes)
        {
            foreach (var b in bytes)
                text.WriteByte(b);
        }

        /// <summary>
        /// A constant by what it is, not by its number.
        /// </summary>
        void Constant(int index)
        {
            if (index == 0)
            {
                text.WriteByte(0);
                return;
            }

            if (++depth > 100)
                throw new InvalidDataException(); // one that comes back to itself

            var at = constants[index];
            var tag = data[at];
            text.WriteByte(tag);
            switch (tag)
            {
                case 1:
                    var length = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(at + 1));
                    Write(length);
                    Write(data.Slice(at + 3, length));
                    break;
                case 3 or 4:
                    Write(data.Slice(at + 1, 4));
                    break;
                case 5 or 6:
                    Write(data.Slice(at + 1, 8));
                    break;
                case 7 or 8 or 16 or 19 or 20:
                    Constant(BinaryPrimitives.ReadUInt16BigEndian(data.Slice(at + 1)));
                    break;
                case 15:
                    text.WriteByte(data[at + 1]);
                    Constant(BinaryPrimitives.ReadUInt16BigEndian(data.Slice(at + 2)));
                    break;
                case 17 or 18:
                    Bootstrap(BinaryPrimitives.ReadUInt16BigEndian(data.Slice(at + 1)));
                    Constant(BinaryPrimitives.ReadUInt16BigEndian(data.Slice(at + 3)));
                    break;
                default:
                    Constant(BinaryPrimitives.ReadUInt16BigEndian(data.Slice(at + 1)));
                    Constant(BinaryPrimitives.ReadUInt16BigEndian(data.Slice(at + 3)));
                    break;
            }

            depth--;
        }

        void Bootstrap(int index)
        {
            var back = pos;
            pos = bootstrapMethods != 0 ? bootstrapMethods : throw new InvalidDataException();
            if (index >= U2())
                throw new InvalidDataException();

            for (; index > 0; index--)
            {
                U2();
                Skip(U2() * 2);
            }

            Constant(U2());
            Constants();
            pos = back;
        }

        /// <summary>
        /// A count and as many constants.
        /// </summary>
        void Constants()
        {
            var count = U2();
            Write(count);
            for (; count > 0; count--)
                Constant(U2());
        }

        readonly string Name(int index)
        {
            var at = constants[index];
            return System.Text.Encoding.UTF8.GetString(data.Slice(at + 3, BinaryPrimitives.ReadUInt16BigEndian(data.Slice(at + 1))).ToArray());
        }

        void Class()
        {
            Write(BinaryPrimitives.ReadUInt16BigEndian(data.Slice(6)));
            var start = pos;
            FindBootstrapMethods();
            pos = start;
            Write(U2());
            Constant(U2());
            Constant(U2());
            Constants();
            Members();
            Members();
            Attributes();
        }

        void FindBootstrapMethods()
        {
            pos += 6;
            Skip(U2() * 2);
            for (var kind = 0; kind < 2; kind++)
            {
                for (var members = U2(); members > 0; members--)
                {
                    pos += 6;
                    for (var n = U2(); n > 0; n--)
                    {
                        pos += 2;
                        Skip(S4());
                    }
                }
            }

            for (var n = U2(); n > 0; n--)
            {
                var name = U2();
                var length = S4();
                if (Name(name) == "BootstrapMethods")
                    bootstrapMethods = pos;
                pos += length;
            }
        }

        /// <summary>
        /// The fields or the methods, in the order of their texts: a tool may add them from a set.
        /// </summary>
        void Members()
        {
            var all = new List<byte[]>();
            var to = text;
            for (var count = U2(); count > 0; count--)
            {
                text = new MemoryStream();
                Write(U2());
                Constant(U2());
                Constant(U2());
                Attributes();
                all.Add(text.ToArray());
            }

            text = to;
            all.Sort((x, y) => x.AsSpan().SequenceCompareTo(y));
            Write(all.Count);
            foreach (var member in all)
                Write(member);
        }

        /// <summary>
        /// The attributes in the order of their names.
        /// </summary>
        void Attributes()
        {
            var all = new List<(string Name, byte[] Text)>();
            var to = text;
            for (var n = U2(); n > 0; n--)
            {
                var name = Name(U2());
                var length = S4();
                var end = pos + length;
                text = new MemoryStream();
                if (Attribute(name))
                {
                    if (pos != end)
                        throw new InvalidDataException();
                    all.Add((name, text.ToArray()));
                }

                pos = end;
            }

            text = to;
            all.Sort((x, y) => string.CompareOrdinal(x.Name, y.Name));
            Write(all.Count);
            foreach (var (name, body) in all)
            {
                Write(System.Text.Encoding.UTF8.GetBytes(name));
                Write(body.Length);
                Write(body);
            }
        }

        /// <summary>
        /// Writes what the attribute at the position says. Returns false for one that says nothing about the class at run time.
        /// </summary>
        bool Attribute(string name)
        {
            switch (name)
            {
                case "Code":
                    Code();
                    return true;
                case "ConstantValue" or "Signature" or "NestHost":
                    Constant(U2());
                    return true;
                case "Synthetic" or "Deprecated":
                    return true;
                case "Exceptions" or "NestMembers" or "PermittedSubclasses":
                    Constants();
                    return true;
                case "EnclosingMethod":
                    Constant(U2());
                    Constant(U2());
                    return true;
                case "MethodParameters":
                    for (var n = U1(); n > 0; n--)
                    {
                        Constant(U2());
                        Write(U2());
                    }
                    return true;
                case "InnerClasses":
                    InnerClasses();
                    return true;
                case "Record":
                    for (var n = U2(); n > 0; n--)
                    {
                        Constant(U2());
                        Constant(U2());
                        Attributes();
                    }
                    return true;
                case "AnnotationDefault":
                    ElementValue();
                    return true;
                case "RuntimeVisibleAnnotations":
                    Annotations();
                    return true;
                case "RuntimeVisibleParameterAnnotations":
                    for (var n = U1(); n > 0; n--)
                        Annotations();
                    return true;
                case "RuntimeVisibleTypeAnnotations":
                    for (var n = U2(); n > 0; n--)
                        TypeAnnotation();
                    return true;
                default:
                    return false;
            }
        }

        void InnerClasses()
        {
            var all = new List<byte[]>();
            var to = text;
            for (var n = U2(); n > 0; n--)
            {
                text = new MemoryStream();
                Constant(U2());
                Constant(U2());
                Constant(U2());
                Write(U2());
                all.Add(text.ToArray());
            }

            text = to;
            all.Sort((x, y) => x.AsSpan().SequenceCompareTo(y));
            Write(all.Count);
            foreach (var one in all)
                Write(one);
        }

        void Annotations()
        {
            var count = U2();
            Write(count);
            for (; count > 0; count--)
                Annotation();
        }

        void Annotation()
        {
            Constant(U2());
            var count = U2();
            Write(count);
            for (; count > 0; count--)
            {
                Constant(U2());
                ElementValue();
            }
        }

        void ElementValue()
        {
            var tag = U1();
            text.WriteByte((byte)tag);
            switch ((char)tag)
            {
                case 'e':
                    Constant(U2());
                    Constant(U2());
                    break;
                case '@':
                    Annotation();
                    break;
                case '[':
                    var count = U2();
                    Write(count);
                    for (; count > 0; count--)
                        ElementValue();
                    break;
                default:
                    Constant(U2());
                    break;
            }
        }

        void TypeAnnotation()
        {
            var target = U1();
            text.WriteByte((byte)target);
            // where in the code it is goes by offsets, and only a reader of the class file sees those
            var size = target switch
            {
                0x00 or 0x01 or 0x16 => 1,
                0x10 or 0x11 or 0x12 or 0x17 => 2,
                0x13 or 0x14 or 0x15 => 0,
                0x40 or 0x41 => -1,
                0x42 or 0x43 or 0x44 or 0x45 or 0x46 => -2,
                0x47 or 0x48 or 0x49 or 0x4A or 0x4B => -3,
                _ => throw new InvalidDataException(),
            };
            if (size >= 0)
            {
                Write(data.Slice(pos, size));
                pos += size;
            }
            else if (size == -1)
            {
                Skip(U2() * 6);
            }
            else
            {
                pos -= size;
            }

            var path = U1();
            Write(path);
            Write(data.Slice(pos, path * 2));
            pos += path * 2;
            Annotation();
        }

        /// <summary>
        /// The instructions, each by what it does: the targets of jumps and the handlers by the number of the instruction.
        /// </summary>
        void Code()
        {
            pos += 4;
            var length = S4();
            var start = pos;
            var end = start + length;
            var number = new int[length + 1];
            var count = 0;
            for (var at = start; at < end; at += Size(at, start))
                number[at - start] = count++;
            number[length] = count;
            Write(count);

            while (pos < end)
            {
                var from = pos - start;
                var op = U1();
                switch (op)
                {
                    case 0x10:
                        text.WriteByte((byte)op);
                        text.WriteByte((byte)U1());
                        break;
                    case 0x11:
                        text.WriteByte((byte)op);
                        Write(U2());
                        break;
                    case 0x12:
                        text.WriteByte(0x12);
                        Constant(U1());
                        break;
                    case 0x13:
                        text.WriteByte(0x12);
                        Constant(U2());
                        break;
                    case >= 0x15 and <= 0x19 or >= 0x36 and <= 0x3A or 0xA9:
                        text.WriteByte((byte)op);
                        Write(U1());
                        break;
                    case >= 0x1A and <= 0x2D:
                        text.WriteByte((byte)(0x15 + (op - 0x1A) / 4));
                        Write((op - 0x1A) % 4);
                        break;
                    case >= 0x3B and <= 0x4E:
                        text.WriteByte((byte)(0x36 + (op - 0x3B) / 4));
                        Write((op - 0x3B) % 4);
                        break;
                    case 0x84:
                        text.WriteByte((byte)op);
                        Write(U1());
                        Write((sbyte)U1());
                        break;
                    case >= 0x99 and <= 0xA8 or 0xC6 or 0xC7:
                        text.WriteByte((byte)op);
                        Write(number[from + (short)U2()]);
                        break;
                    case 0xC8 or 0xC9:
                        text.WriteByte((byte)(op - 0xC8 + 0xA7));
                        Write(number[from + S4()]);
                        break;
                    case 0xAA:
                        text.WriteByte((byte)op);
                        pos = start + ((from + 4) & ~3);
                        Write(number[from + S4()]);
                        var low = S4();
                        var high = S4();
                        Write(low);
                        Write(high);
                        for (var i = (long)low; i <= high; i++)
                            Write(number[from + S4()]);
                        break;
                    case 0xAB:
                        text.WriteByte((byte)op);
                        pos = start + ((from + 4) & ~3);
                        Write(number[from + S4()]);
                        var pairs = S4();
                        Write(pairs);
                        for (; pairs > 0; pairs--)
                        {
                            Write(S4());
                            Write(number[from + S4()]);
                        }
                        break;
                    case 0x14 or >= 0xB2 and <= 0xB8 or 0xBB or 0xBD or 0xC0 or 0xC1:
                        text.WriteByte((byte)op);
                        Constant(U2());
                        break;
                    case 0xB9 or 0xBA:
                        text.WriteByte((byte)op);
                        Constant(U2());
                        pos += 2;
                        break;
                    case 0xBC:
                        text.WriteByte((byte)op);
                        text.WriteByte((byte)U1());
                        break;
                    case 0xC5:
                        text.WriteByte((byte)op);
                        Constant(U2());
                        text.WriteByte((byte)U1());
                        break;
                    case 0xC4:
                        op = U1();
                        text.WriteByte((byte)op);
                        Write(U2());
                        if (op == 0x84)
                            Write((short)U2());
                        break;
                    default:
                        text.WriteByte((byte)op);
                        break;
                }
            }

            var handlers = U2();
            Write(handlers);
            for (; handlers > 0; handlers--)
            {
                Write(number[U2()]);
                Write(number[U2()]);
                Write(number[U2()]);
                Constant(U2());
            }

            Attributes();
        }

        /// <summary>
        /// The length of the instruction at the given position of the code that starts at the other.
        /// </summary>
        readonly int Size(int at, int start)
        {
            switch (data[at])
            {
                case 0x10 or 0x12 or >= 0x15 and <= 0x19 or >= 0x36 and <= 0x3A or 0xA9 or 0xBC:
                    return 2;
                case 0x11 or 0x13 or 0x14 or 0x84 or >= 0x99 and <= 0xA8 or >= 0xB2 and <= 0xB8 or 0xBB or 0xBD or 0xC0 or 0xC1 or 0xC6 or 0xC7:
                    return 3;
                case 0xC5:
                    return 4;
                case 0xB9 or 0xBA or 0xC8 or 0xC9:
                    return 5;
                case 0xC4:
                    return data[at + 1] == 0x84 ? 6 : 4;
                case 0xAA:
                    var table = start + ((at - start + 4) & ~3);
                    return checked(table + 12 + (BinaryPrimitives.ReadInt32BigEndian(data.Slice(table + 8)) - BinaryPrimitives.ReadInt32BigEndian(data.Slice(table + 4)) + 1) * 4 - at);
                case 0xAB:
                    var pairs = start + ((at - start + 4) & ~3);
                    return checked(pairs + 8 + BinaryPrimitives.ReadInt32BigEndian(data.Slice(pairs + 4)) * 8 - at);
                default:
                    return 1;
            }
        }

    }

}
