/*
  Copyright (C) 2008-2013 Jeroen Frijters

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
using System.Collections.Generic;

using IKVM.CoreLib.Diagnostics;

#if IMPORTER
using IKVM.Reflection;
using IKVM.Reflection.Emit;
using IKVM.Tools.Importer;

using Type = IKVM.Reflection.Type;
#else
using System.Reflection;
using System.Reflection.Emit;
#endif

using Instruction = IKVM.Runtime.ClassFile.Method.Instruction;
using InstructionFlags = IKVM.Runtime.ClassFile.Method.InstructionFlags;

namespace IKVM.Runtime
{

    static class Intrinsics
    {

        private delegate bool Emitter(EmitIntrinsicContext eic);

        private struct IntrinsicKey : IEquatable<IntrinsicKey>
        {
            private readonly string className;
            private readonly string methodName;
            private readonly string methodSignature;

            internal IntrinsicKey(string className, string methodName, string methodSignature)
            {
                this.className = string.Intern(className);
                this.methodName = string.Intern(methodName);
                this.methodSignature = string.Intern(methodSignature);
            }

            internal IntrinsicKey(RuntimeJavaMethod mw)
            {
                this.className = mw.DeclaringType.Name;
                this.methodName = mw.Name;
                this.methodSignature = mw.Signature;
            }

            public override bool Equals(object obj)
            {
                return Equals((IntrinsicKey)obj);
            }

            public bool Equals(IntrinsicKey other)
            {
                return ReferenceEquals(className, other.className) && ReferenceEquals(methodName, other.methodName) && ReferenceEquals(methodSignature, other.methodSignature);
            }

            public override int GetHashCode()
            {
                return methodName.GetHashCode();
            }
        }

        static readonly Dictionary<IntrinsicKey, Emitter> intrinsics = Register();

        static Dictionary<IntrinsicKey, Emitter> Register()
        {
            var intrinsics = new Dictionary<IntrinsicKey, Emitter>();
            intrinsics.Add(new IntrinsicKey("java.lang.Object", "getClass", "()Ljava.lang.Class;"), Object_getClass);
            intrinsics.Add(new IntrinsicKey("java.lang.Class", "desiredAssertionStatus", "()Z"), Class_desiredAssertionStatus);
            intrinsics.Add(new IntrinsicKey("java.lang.Float", "floatToRawIntBits", "(F)I"), Float_floatToRawIntBits);
            intrinsics.Add(new IntrinsicKey("java.lang.Float", "intBitsToFloat", "(I)F"), Float_intBitsToFloat);
            intrinsics.Add(new IntrinsicKey("java.lang.Double", "doubleToRawLongBits", "(D)J"), Double_doubleToRawLongBits);
            intrinsics.Add(new IntrinsicKey("java.lang.Double", "longBitsToDouble", "(J)D"), Double_longBitsToDouble);
            intrinsics.Add(new IntrinsicKey("java.lang.Math", "max", "(DD)D"), Math_max_double);
            intrinsics.Add(new IntrinsicKey("java.lang.Math", "min", "(DD)D"), Math_min_double);
            intrinsics.Add(new IntrinsicKey("java.lang.Math", "max", "(FF)F"), Math_max_float);
            intrinsics.Add(new IntrinsicKey("java.lang.Math", "min", "(FF)F"), Math_min_float);
            intrinsics.Add(new IntrinsicKey("java.lang.Math", "sqrt", "(D)D"), Math_sqrt);
            intrinsics.Add(new IntrinsicKey("java.lang.StrictMath", "sqrt", "(D)D"), Math_sqrt);
            intrinsics.Add(new IntrinsicKey("java.lang.Math", "floor", "(D)D"), Math_floor);
            intrinsics.Add(new IntrinsicKey("java.lang.StrictMath", "floor", "(D)D"), Math_floor);
            intrinsics.Add(new IntrinsicKey("java.lang.Math", "ceil", "(D)D"), Math_ceil);
            intrinsics.Add(new IntrinsicKey("java.lang.StrictMath", "ceil", "(D)D"), Math_ceil);
            intrinsics.Add(new IntrinsicKey("java.lang.Integer", "numberOfTrailingZeros", "(I)I"), Integer_numberOfTrailingZeros);
            intrinsics.Add(new IntrinsicKey("java.lang.Long", "numberOfTrailingZeros", "(J)I"), Long_numberOfTrailingZeros);
            intrinsics.Add(new IntrinsicKey("java.lang.Integer", "numberOfLeadingZeros", "(I)I"), Integer_numberOfLeadingZeros);
            intrinsics.Add(new IntrinsicKey("java.lang.Long", "numberOfLeadingZeros", "(J)I"), Long_numberOfLeadingZeros);
            intrinsics.Add(new IntrinsicKey("java.lang.Integer", "bitCount", "(I)I"), Integer_bitCount);
            intrinsics.Add(new IntrinsicKey("java.lang.Long", "bitCount", "(J)I"), Long_bitCount);
            intrinsics.Add(new IntrinsicKey("java.lang.System", "identityHashCode", "(Ljava.lang.Object;)I"), System_identityHashCode);
            intrinsics.Add(new IntrinsicKey("java.lang.System", "arraycopy", "(Ljava.lang.Object;ILjava.lang.Object;II)V"), System_arraycopy);
            intrinsics.Add(new IntrinsicKey("java.util.concurrent.atomic.AtomicReferenceFieldUpdater", "newUpdater", "(Ljava.lang.Class;Ljava.lang.Class;Ljava.lang.String;)Ljava.util.concurrent.atomic.AtomicReferenceFieldUpdater;"), AtomicReferenceFieldUpdater_newUpdater);
#if IMPORTER
            intrinsics.Add(new IntrinsicKey("sun.reflect.Reflection", "getCallerClass", "()Ljava.lang.Class;"), Reflection_getCallerClass);
            intrinsics.Add(new IntrinsicKey("jdk.internal.reflect.Reflection", "getCallerClass", "()Ljava.lang.Class;"), Reflection_getCallerClass);
            intrinsics.Add(new IntrinsicKey("ikvm.internal.CallerID", "getCallerID", "()Likvm.internal.CallerID;"), CallerID_getCallerID);
#endif
            intrinsics.Add(new IntrinsicKey("ikvm.runtime.Util", "getInstanceTypeFromClass", "(Ljava.lang.Class;)Lcli.System.Type;"), Util_getInstanceTypeFromClass);
#if IMPORTER
            // this only applies to the core class library, so makes no sense in dynamic mode
            intrinsics.Add(new IntrinsicKey("java.lang.Class", "getPrimitiveClass", "(Ljava.lang.String;)Ljava.lang.Class;"), Class_getPrimitiveClass);
#endif
            intrinsics.Add(new IntrinsicKey("java.lang.ThreadLocal", "<init>", "()V"), ThreadLocal_new);
            intrinsics.Add(new IntrinsicKey("sun.misc.Unsafe", "ensureClassInitialized", "(Ljava.lang.Class;)V"), Unsafe_ensureClassInitialized);
            // note that the following intrinsics don't pay off on CLR v2, but they do on CLR v4
            intrinsics.Add(new IntrinsicKey("sun.misc.Unsafe", "putObject", "(Ljava.lang.Object;JLjava.lang.Object;)V"), Unsafe_putObject);
            intrinsics.Add(new IntrinsicKey("sun.misc.Unsafe", "putOrderedObject", "(Ljava.lang.Object;JLjava.lang.Object;)V"), Unsafe_putOrderedObject);
            intrinsics.Add(new IntrinsicKey("sun.misc.Unsafe", "putObjectVolatile", "(Ljava.lang.Object;JLjava.lang.Object;)V"), Unsafe_putObjectVolatile);
            intrinsics.Add(new IntrinsicKey("sun.misc.Unsafe", "getObjectVolatile", "(Ljava.lang.Object;J)Ljava.lang.Object;"), Unsafe_getObjectVolatile);
            intrinsics.Add(new IntrinsicKey("sun.misc.Unsafe", "getObject", "(Ljava.lang.Object;J)Ljava.lang.Object;"), Unsafe_getObjectVolatile);
            intrinsics.Add(new IntrinsicKey("sun.misc.Unsafe", "compareAndSwapObject", "(Ljava.lang.Object;JLjava.lang.Object;Ljava.lang.Object;)Z"), Unsafe_compareAndSwapObject);
            intrinsics.Add(new IntrinsicKey("sun.misc.Unsafe", "getAndSetObject", "(Ljava.lang.Object;JLjava.lang.Object;)Ljava.lang.Object;"), Unsafe_getAndSetObject);
            intrinsics.Add(new IntrinsicKey("sun.misc.Unsafe", "compareAndSwapInt", "(Ljava.lang.Object;JII)Z"), Unsafe_compareAndSwapInt);
            intrinsics.Add(new IntrinsicKey("sun.misc.Unsafe", "getAndAddInt", "(Ljava.lang.Object;JI)I"), Unsafe_getAndAddInt);
            intrinsics.Add(new IntrinsicKey("sun.misc.Unsafe", "compareAndSwapLong", "(Ljava.lang.Object;JJJ)Z"), Unsafe_compareAndSwapLong);
            // Off-heap scalar accessors. Unsafe.get/put<T>(null, address) and the single-arg
            // get/put<T>(address) forms read/write raw native memory at `address`. Lowering them
            // to a direct ldind/stind (instead of the virtual method + Externs call) lets the wasm
            // jiterpreter trace native-memory loops -- notably LWJGL MemoryUtil.memGetInt ->
            // Unsafe.getInt(null, ptr), the NativeImage per-pixel hot path. The object+offset
            // (managed) form is left to the normal call (the emitters fall through for it).
            intrinsics.Add(new IntrinsicKey("sun.misc.Unsafe", "getByte", "(Ljava.lang.Object;J)B"), Unsafe_getByteOffHeap);
            intrinsics.Add(new IntrinsicKey("sun.misc.Unsafe", "getShort", "(Ljava.lang.Object;J)S"), Unsafe_getShortOffHeap);
            intrinsics.Add(new IntrinsicKey("sun.misc.Unsafe", "getInt", "(Ljava.lang.Object;J)I"), Unsafe_getIntOffHeap);
            intrinsics.Add(new IntrinsicKey("sun.misc.Unsafe", "getLong", "(Ljava.lang.Object;J)J"), Unsafe_getLongOffHeap);
            intrinsics.Add(new IntrinsicKey("sun.misc.Unsafe", "putByte", "(Ljava.lang.Object;JB)V"), Unsafe_putByteOffHeap);
            intrinsics.Add(new IntrinsicKey("sun.misc.Unsafe", "putShort", "(Ljava.lang.Object;JS)V"), Unsafe_putShortOffHeap);
            intrinsics.Add(new IntrinsicKey("sun.misc.Unsafe", "putInt", "(Ljava.lang.Object;JI)V"), Unsafe_putIntOffHeap);
            intrinsics.Add(new IntrinsicKey("sun.misc.Unsafe", "putLong", "(Ljava.lang.Object;JJ)V"), Unsafe_putLongOffHeap);
            intrinsics.Add(new IntrinsicKey("sun.misc.Unsafe", "getByte", "(J)B"), Unsafe_getByteAbs);
            intrinsics.Add(new IntrinsicKey("sun.misc.Unsafe", "getShort", "(J)S"), Unsafe_getShortAbs);
            intrinsics.Add(new IntrinsicKey("sun.misc.Unsafe", "getInt", "(J)I"), Unsafe_getIntAbs);
            intrinsics.Add(new IntrinsicKey("sun.misc.Unsafe", "getLong", "(J)J"), Unsafe_getLongAbs);
            intrinsics.Add(new IntrinsicKey("sun.misc.Unsafe", "putByte", "(JB)V"), Unsafe_putByteAbs);
            intrinsics.Add(new IntrinsicKey("sun.misc.Unsafe", "putShort", "(JS)V"), Unsafe_putShortAbs);
            intrinsics.Add(new IntrinsicKey("sun.misc.Unsafe", "putInt", "(JI)V"), Unsafe_putIntAbs);
            intrinsics.Add(new IntrinsicKey("sun.misc.Unsafe", "putLong", "(JJ)V"), Unsafe_putLongAbs);
            // wasm fork: the float/double forms too. Sodium's vertex writers call putFloat(long, float) directly (five
            // per glyph vertex), and each went through the IKVM.Java stub and the extern (R352).
            intrinsics.Add(new IntrinsicKey("sun.misc.Unsafe", "getFloat", "(Ljava.lang.Object;J)F"), Unsafe_getFloatOffHeap);
            intrinsics.Add(new IntrinsicKey("sun.misc.Unsafe", "getDouble", "(Ljava.lang.Object;J)D"), Unsafe_getDoubleOffHeap);
            intrinsics.Add(new IntrinsicKey("sun.misc.Unsafe", "putFloat", "(Ljava.lang.Object;JF)V"), Unsafe_putFloatOffHeap);
            intrinsics.Add(new IntrinsicKey("sun.misc.Unsafe", "putDouble", "(Ljava.lang.Object;JD)V"), Unsafe_putDoubleOffHeap);
            intrinsics.Add(new IntrinsicKey("sun.misc.Unsafe", "getFloat", "(J)F"), Unsafe_getFloatAbs);
            intrinsics.Add(new IntrinsicKey("sun.misc.Unsafe", "getDouble", "(J)D"), Unsafe_getDoubleAbs);
            intrinsics.Add(new IntrinsicKey("sun.misc.Unsafe", "putFloat", "(JF)V"), Unsafe_putFloatAbs);
            intrinsics.Add(new IntrinsicKey("sun.misc.Unsafe", "putDouble", "(JD)V"), Unsafe_putDoubleAbs);
            RegisterJdk25Unsafe(intrinsics);
            intrinsics.Add(new IntrinsicKey("jdk.internal.util.Preconditions", "checkIndex", "(IILjava.util.function.BiFunction;)I"), Preconditions_checkIndex);
            RegisterJdk25ScopedMemoryAccess(intrinsics);
            return intrinsics;
        }

        /// <summary>
        /// The JDK 25 class library's own Unsafe, jdk.internal.misc.Unsafe, which the JDK's classes call (sun.misc.Unsafe is
        /// a wrapper for everyone else): the same operations under their JDK 9+ names, to the same emitters. The acquire,
        /// release and opaque forms get the volatile ones' code, which orders at least as strongly; a weak compare-and-set
        /// may fail spuriously, so the strong one is one. The emitters only fire on the shapes they recognize (an array,
        /// or a field whose offset a static final of the caller's class holds), and leave every other call alone.
        /// </summary>
        static void RegisterJdk25Unsafe(Dictionary<IntrinsicKey, Emitter> intrinsics)
        {
            const string U = "jdk.internal.misc.Unsafe";
            intrinsics.Add(new IntrinsicKey(U, "ensureClassInitialized", "(Ljava.lang.Class;)V"), Unsafe_ensureClassInitialized);

            foreach (var name in new[] { "getReference", "getReferenceVolatile", "getReferenceAcquire", "getReferenceOpaque" })
                intrinsics.Add(new IntrinsicKey(U, name, "(Ljava.lang.Object;J)Ljava.lang.Object;"), Unsafe_getObjectVolatile);

            intrinsics.Add(new IntrinsicKey(U, "putReference", "(Ljava.lang.Object;JLjava.lang.Object;)V"), Unsafe_putObject);
            intrinsics.Add(new IntrinsicKey(U, "putReferenceVolatile", "(Ljava.lang.Object;JLjava.lang.Object;)V"), Unsafe_putObjectVolatile);
            intrinsics.Add(new IntrinsicKey(U, "putReferenceRelease", "(Ljava.lang.Object;JLjava.lang.Object;)V"), Unsafe_putOrderedObject);
            intrinsics.Add(new IntrinsicKey(U, "putReferenceOpaque", "(Ljava.lang.Object;JLjava.lang.Object;)V"), Unsafe_putOrderedObject);

            foreach (var name in new[] { "compareAndSetReference", "weakCompareAndSetReference", "weakCompareAndSetReferencePlain", "weakCompareAndSetReferenceAcquire", "weakCompareAndSetReferenceRelease" })
                intrinsics.Add(new IntrinsicKey(U, name, "(Ljava.lang.Object;JLjava.lang.Object;Ljava.lang.Object;)Z"), Unsafe_compareAndSwapObject);
            foreach (var name in new[] { "compareAndSetInt", "weakCompareAndSetInt", "weakCompareAndSetIntPlain", "weakCompareAndSetIntAcquire", "weakCompareAndSetIntRelease" })
                intrinsics.Add(new IntrinsicKey(U, name, "(Ljava.lang.Object;JII)Z"), Unsafe_compareAndSwapInt);
            foreach (var name in new[] { "compareAndSetLong", "weakCompareAndSetLong", "weakCompareAndSetLongPlain", "weakCompareAndSetLongAcquire", "weakCompareAndSetLongRelease" })
                intrinsics.Add(new IntrinsicKey(U, name, "(Ljava.lang.Object;JJJ)Z"), Unsafe_compareAndSwapLong);

            intrinsics.Add(new IntrinsicKey(U, "getAndSetReference", "(Ljava.lang.Object;JLjava.lang.Object;)Ljava.lang.Object;"), Unsafe_getAndSetObject);
            intrinsics.Add(new IntrinsicKey(U, "getAndAddInt", "(Ljava.lang.Object;JI)I"), Unsafe_getAndAddInt);
            intrinsics.Add(new IntrinsicKey(U, "getAndAddLong", "(Ljava.lang.Object;JJ)J"), Unsafe_getAndAddLong);

            // the off-heap scalar accessors, as sun.misc.Unsafe's above
            intrinsics.Add(new IntrinsicKey(U, "getByte", "(Ljava.lang.Object;J)B"), Unsafe_getByteOffHeap);
            intrinsics.Add(new IntrinsicKey(U, "getShort", "(Ljava.lang.Object;J)S"), Unsafe_getShortOffHeap);
            intrinsics.Add(new IntrinsicKey(U, "getInt", "(Ljava.lang.Object;J)I"), Unsafe_getIntOffHeap);
            intrinsics.Add(new IntrinsicKey(U, "getLong", "(Ljava.lang.Object;J)J"), Unsafe_getLongOffHeap);
            intrinsics.Add(new IntrinsicKey(U, "getFloat", "(Ljava.lang.Object;J)F"), Unsafe_getFloatOffHeap);
            intrinsics.Add(new IntrinsicKey(U, "getDouble", "(Ljava.lang.Object;J)D"), Unsafe_getDoubleOffHeap);
            intrinsics.Add(new IntrinsicKey(U, "putByte", "(Ljava.lang.Object;JB)V"), Unsafe_putByteOffHeap);
            intrinsics.Add(new IntrinsicKey(U, "putShort", "(Ljava.lang.Object;JS)V"), Unsafe_putShortOffHeap);
            intrinsics.Add(new IntrinsicKey(U, "putInt", "(Ljava.lang.Object;JI)V"), Unsafe_putIntOffHeap);
            intrinsics.Add(new IntrinsicKey(U, "putLong", "(Ljava.lang.Object;JJ)V"), Unsafe_putLongOffHeap);
            intrinsics.Add(new IntrinsicKey(U, "putFloat", "(Ljava.lang.Object;JF)V"), Unsafe_putFloatOffHeap);
            intrinsics.Add(new IntrinsicKey(U, "putDouble", "(Ljava.lang.Object;JD)V"), Unsafe_putDoubleOffHeap);
            intrinsics.Add(new IntrinsicKey(U, "getByte", "(J)B"), Unsafe_getByteAbs);
            intrinsics.Add(new IntrinsicKey(U, "getShort", "(J)S"), Unsafe_getShortAbs);
            intrinsics.Add(new IntrinsicKey(U, "getInt", "(J)I"), Unsafe_getIntAbs);
            intrinsics.Add(new IntrinsicKey(U, "getLong", "(J)J"), Unsafe_getLongAbs);
            intrinsics.Add(new IntrinsicKey(U, "getFloat", "(J)F"), Unsafe_getFloatAbs);
            intrinsics.Add(new IntrinsicKey(U, "getDouble", "(J)D"), Unsafe_getDoubleAbs);
            intrinsics.Add(new IntrinsicKey(U, "putByte", "(JB)V"), Unsafe_putByteAbs);
            intrinsics.Add(new IntrinsicKey(U, "putShort", "(JS)V"), Unsafe_putShortAbs);
            intrinsics.Add(new IntrinsicKey(U, "putInt", "(JI)V"), Unsafe_putIntAbs);
            intrinsics.Add(new IntrinsicKey(U, "putLong", "(JJ)V"), Unsafe_putLongAbs);
            intrinsics.Add(new IntrinsicKey(U, "putFloat", "(JF)V"), Unsafe_putFloatAbs);
            intrinsics.Add(new IntrinsicKey(U, "putDouble", "(JD)V"), Unsafe_putDoubleAbs);
        }

        /// <summary>
        /// JDK 9+'s ScopedMemoryAccess, through which every Buffer reads and writes its memory: a session check, then
        /// Unsafe's unaligned and byte-order forms, then the native, three levels of calls with exception handlers (which
        /// keep them from being inlined) where JDK 8's direct buffers called Unsafe's native at once. A direct buffer has
        /// no session and no base object, and for it the access is a load or store at the address.
        /// </summary>
        static void RegisterJdk25ScopedMemoryAccess(Dictionary<IntrinsicKey, Emitter> intrinsics)
        {
            const string S = "jdk.internal.misc.ScopedMemoryAccess";
            const string P = "Ljdk.internal.foreign.MemorySessionImpl;Ljava.lang.Object;J";
            foreach (var t in new[] { "B", "S", "C", "I", "J", "F", "D" })
            {
                var name = ScopedMemoryAccessTypeName(t);
                intrinsics.Add(new IntrinsicKey(S, "get" + name, "(" + P + ")" + t), ScopedMemoryAccess_access);
                intrinsics.Add(new IntrinsicKey(S, "put" + name, "(" + P + t + ")V"), ScopedMemoryAccess_access);
            }
            foreach (var t in new[] { "S", "C", "I", "J" })
            {
                var name = ScopedMemoryAccessTypeName(t);
                intrinsics.Add(new IntrinsicKey(S, "get" + name + "Unaligned", "(" + P + "Z)" + t), ScopedMemoryAccess_access);
                intrinsics.Add(new IntrinsicKey(S, "put" + name + "Unaligned", "(" + P + t + "Z)V"), ScopedMemoryAccess_access);
            }
        }

        static string ScopedMemoryAccessTypeName(string descriptor) => descriptor switch
        {
            "B" => "Byte",
            "S" => "Short",
            "C" => "Char",
            "I" => "Int",
            "J" => "Long",
            "F" => "Float",
            "D" => "Double",
            _ => throw new InvalidOperationException(),
        };

        /// <summary>
        /// ScopedMemoryAccess.get/put[Unaligned](session, base, offset[, value][, bigEndian]): with no session and no base,
        /// the load or store at the address, the value's bytes reversed for the opposite byte order; else the call.
        /// </summary>
        static bool ScopedMemoryAccess_access(EmitIntrinsicContext eic)
        {
            // the byte order the unaligned forms convert from is the host's, which this assumes is little-endian
            if (BitConverter.IsLittleEndian == false)
                return false;

            var mw = eic.Method;
            var context = mw.DeclaringType.Context;
            var primitives = context.PrimitiveJavaTypeFactory;
            var parameters = mw.GetParameters();
            var put = mw.Name.StartsWith("put");
            var unaligned = mw.Name.EndsWith("Unaligned");
            var type = put ? parameters[3] : mw.ReturnType;

            OpCode load, store;
            string box = null, swapSig = null;
            if (type == primitives.BYTE)
                (load, store) = (OpCodes.Ldind_I1, OpCodes.Stind_I1);
            else if (type == primitives.SHORT)
                (load, store, box, swapSig) = (OpCodes.Ldind_I2, OpCodes.Stind_I2, "java.lang.Short", "(S)S");
            else if (type == primitives.CHAR)
                (load, store, box, swapSig) = (OpCodes.Ldind_U2, OpCodes.Stind_I2, "java.lang.Character", "(C)C");
            else if (type == primitives.INT)
                (load, store, box, swapSig) = (OpCodes.Ldind_I4, OpCodes.Stind_I4, "java.lang.Integer", "(I)I");
            else if (type == primitives.LONG)
                (load, store, box, swapSig) = (OpCodes.Ldind_I8, OpCodes.Stind_I8, "java.lang.Long", "(J)J");
            else if (type == primitives.FLOAT)
                (load, store) = (OpCodes.Ldind_R4, OpCodes.Stind_R4);
            else if (type == primitives.DOUBLE)
                (load, store) = (OpCodes.Ldind_R8, OpCodes.Stind_R8);
            else
                return false;

            // the reversal for the other byte order: the type's reverseBytes
            RuntimeJavaMethod swap = null;
            if (unaligned)
            {
                swap = context.ClassLoaderFactory.GetBootstrapClassLoader().TryLoadClassByName(box)?.GetMethod("reverseBytes", swapSig, false);
                if (swap == null || swap.IsStatic == false)
                    return false;

                swap.Link();
            }

            var ilgen = eic.Emitter;
            var bigEndian = unaligned ? ilgen.AllocTempLocal(context.Types.Boolean) : null;
            var value = ilgen.AllocTempLocal(type.TypeAsLocalOrStackType);
            var offset = ilgen.AllocTempLocal(context.Types.Int64);
            var @base = ilgen.AllocTempLocal(context.Types.Object);
            var session = ilgen.AllocTempLocal(parameters[0].TypeAsLocalOrStackType);
            var self = ilgen.AllocTempLocal(mw.DeclaringType.TypeAsLocalOrStackType);
            if (unaligned)
                ilgen.Emit(OpCodes.Stloc, bigEndian);
            if (put)
                ilgen.Emit(OpCodes.Stloc, value);
            ilgen.Emit(OpCodes.Stloc, offset);
            ilgen.Emit(OpCodes.Stloc, @base);
            ilgen.Emit(OpCodes.Stloc, session);
            ilgen.Emit(OpCodes.Stloc, self);

            var call = ilgen.DefineLabel();
            var done = ilgen.DefineLabel();
            ilgen.Emit(OpCodes.Ldloc, session);
            ilgen.EmitBrtrue(call);
            ilgen.Emit(OpCodes.Ldloc, @base);
            ilgen.EmitBrtrue(call);

            if (put)
            {
                if (unaligned)
                {
                    var native = ilgen.DefineLabel();
                    ilgen.Emit(OpCodes.Ldloc, bigEndian);
                    ilgen.EmitBrfalse(native);
                    ilgen.Emit(OpCodes.Ldloc, value);
                    swap.EmitCall(ilgen);
                    ilgen.Emit(OpCodes.Stloc, value);
                    ilgen.MarkLabel(native);
                }

                ilgen.Emit(OpCodes.Ldloc, offset);
                ilgen.Emit(OpCodes.Conv_I);
                ilgen.Emit(OpCodes.Ldloc, value);
                if (unaligned)
                    ilgen.EmitUnaligned(1);
                ilgen.Emit(store);
            }
            else
            {
                ilgen.Emit(OpCodes.Ldloc, offset);
                ilgen.Emit(OpCodes.Conv_I);
                if (unaligned)
                    ilgen.EmitUnaligned(1);
                ilgen.Emit(load);
                ilgen.Emit(OpCodes.Stloc, value);
                if (unaligned)
                {
                    var native = ilgen.DefineLabel();
                    ilgen.Emit(OpCodes.Ldloc, bigEndian);
                    ilgen.EmitBrfalse(native);
                    ilgen.Emit(OpCodes.Ldloc, value);
                    swap.EmitCall(ilgen);
                    ilgen.Emit(OpCodes.Stloc, value);
                    ilgen.MarkLabel(native);
                }

                ilgen.Emit(OpCodes.Ldloc, value);
            }

            ilgen.EmitBr(done);

            // a session to check, or a heap buffer's array
            ilgen.MarkLabel(call);
            ilgen.Emit(OpCodes.Ldloc, self);
            ilgen.Emit(OpCodes.Ldloc, session);
            ilgen.Emit(OpCodes.Ldloc, @base);
            ilgen.Emit(OpCodes.Ldloc, offset);
            if (put)
                ilgen.Emit(OpCodes.Ldloc, value);
            if (unaligned)
                ilgen.Emit(OpCodes.Ldloc, bigEndian);
            mw.EmitCall(ilgen);
            ilgen.MarkLabel(done);

            ilgen.ReleaseTempLocal(self);
            ilgen.ReleaseTempLocal(session);
            ilgen.ReleaseTempLocal(@base);
            ilgen.ReleaseTempLocal(offset);
            ilgen.ReleaseTempLocal(value);
            if (bigEndian != null)
                ilgen.ReleaseTempLocal(bigEndian);

            eic.NonLeaf = true;
            return true;
        }

        /// <summary>
        /// JDK 9+'s Preconditions.checkIndex(index, length, oobef), the bounds check of ArrayList's and every Buffer's
        /// indexed accesses (directly or through Objects.checkIndex): the comparisons inline, the call only to throw. The
        /// callers are on both sides of the AOT line, so as a call it would cross it on every access from one of them.
        /// </summary>
        static bool Preconditions_checkIndex(EmitIntrinsicContext eic)
        {
            var ilgen = eic.Emitter;
            // the verifier lets any reference stand for an interface, so oobef is cast where it is passed on
            var oobef = ilgen.AllocTempLocal(eic.Method.DeclaringType.Context.Types.Object);
            var length = ilgen.AllocTempLocal(eic.Method.DeclaringType.Context.Types.Int32);
            var index = ilgen.AllocTempLocal(eic.Method.DeclaringType.Context.Types.Int32);
            ilgen.Emit(OpCodes.Stloc, oobef);
            ilgen.Emit(OpCodes.Stloc, length);
            ilgen.Emit(OpCodes.Stloc, index);

            // index < 0 || index >= length, signed: length may be negative (Buffer.checkIndex(i, nb) past the limit)
            var fail = ilgen.DefineLabel();
            var done = ilgen.DefineLabel();
            ilgen.Emit(OpCodes.Ldloc, index);
            ilgen.EmitLdc_I4(0);
            ilgen.EmitBlt(fail);
            ilgen.Emit(OpCodes.Ldloc, index);
            ilgen.Emit(OpCodes.Ldloc, length);
            ilgen.EmitBge(fail);
            ilgen.Emit(OpCodes.Ldloc, index);
            ilgen.EmitBr(done);

            // the call throws the exception oobef makes
            ilgen.MarkLabel(fail);
            ilgen.Emit(OpCodes.Ldloc, index);
            ilgen.Emit(OpCodes.Ldloc, length);
            ilgen.Emit(OpCodes.Ldloc, oobef);
            eic.Method.GetParameters()[2].EmitCheckcast(ilgen);
            eic.Method.EmitCall(ilgen);
            ilgen.MarkLabel(done);

            ilgen.ReleaseTempLocal(index);
            ilgen.ReleaseTempLocal(length);
            ilgen.ReleaseTempLocal(oobef);
            eic.NonLeaf = true;
            return true;
        }

        /// <summary>
        /// Emits IL that pushes the index scale for the specified array type onto the stack.
        /// </summary>
        /// <param name="eic"></param>
        /// <param name="tw"></param>
        /// <returns></returns>
        static void EmitArrayIndexScale(EmitIntrinsicContext eic, RuntimeJavaType tw)
        {
            var et = tw.ElementTypeWrapper;
            if (et == eic.Context.Context.PrimitiveJavaTypeFactory.BYTE || et == eic.Context.Context.PrimitiveJavaTypeFactory.BOOLEAN)
                eic.Emitter.EmitLdc_I4(1);
            else if (et == eic.Context.Context.PrimitiveJavaTypeFactory.CHAR || et == eic.Context.Context.PrimitiveJavaTypeFactory.SHORT)
                eic.Emitter.EmitLdc_I4(2);
            else if (et == eic.Context.Context.PrimitiveJavaTypeFactory.INT || et == eic.Context.Context.PrimitiveJavaTypeFactory.FLOAT)
                eic.Emitter.EmitLdc_I4(4);
            else if (et == eic.Context.Context.PrimitiveJavaTypeFactory.LONG || et == eic.Context.Context.PrimitiveJavaTypeFactory.DOUBLE)
                eic.Emitter.EmitLdc_I4(8);
            else if (et.IsPrimitive == false && et.IsNonPrimitiveValueType)
                eic.Emitter.Emit(OpCodes.Sizeof, et.TypeAsArrayType);
            else if (et.IsPrimitive == false && et.IsNonPrimitiveValueType == false)
                eic.Emitter.Emit(OpCodes.Sizeof, eic.Context.Context.Types.IntPtr);
            else
                eic.Emitter.EmitLdc_I4(1);
        }

        internal static bool IsIntrinsic(RuntimeJavaMethod mw)
        {
            return intrinsics.ContainsKey(new IntrinsicKey(mw)) && mw.DeclaringType.ClassLoader == mw.DeclaringType.Context.JavaBase.TypeOfJavaLangObject.ClassLoader;
        }

        internal static bool Emit(EmitIntrinsicContext context)
        {
            // note that intrinsics can always refuse to emit code and the code generator will fall back to a normal method call
            return intrinsics[new IntrinsicKey(context.Method)](context);
        }

        private static bool Object_getClass(EmitIntrinsicContext eic)
        {
            // this is the null-check idiom that javac uses (both in its own source and in the code it generates)
            if (eic.MatchRange(0, 2)
                && eic.Match(1, NormalizedByteCode.__pop))
            {
                eic.Emitter.Emit(OpCodes.Dup);
                eic.Emitter.EmitNullCheck();
                return true;
            }
            // this optimizes obj1.getClass() ==/!= obj2.getClass()
            else if (eic.MatchRange(0, 4)
                && eic.Match(1, NormalizedByteCode.__aload)
                && eic.Match(2, NormalizedByteCode.__invokevirtual)
                && (eic.Match(3, NormalizedByteCode.__if_acmpeq) || eic.Match(3, NormalizedByteCode.__if_acmpne))
                && (IsSafeForGetClassOptimization(eic.GetStackTypeWrapper(0, 0)) || IsSafeForGetClassOptimization(eic.GetStackTypeWrapper(2, 0))))
            {
                ClassFile.ConstantPoolItemMI cpi = eic.GetMethodref(2);
                if (cpi.Class == "java.lang.Object" && cpi.Name == "getClass" && cpi.Signature == "()Ljava.lang.Class;")
                {
                    // we can't patch the current opcode, so we have to emit the first call to GetTypeHandle here
                    eic.Emitter.Emit(OpCodes.Callvirt, eic.Method.DeclaringType.Context.CompilerFactory.GetTypeMethod);
                    eic.PatchOpCode(2, NormalizedByteCode.__intrinsic_gettype);
                    return true;
                }
            }
            // this optimizes obj.getClass() == Xxx.class
            else if (eic.MatchRange(0, 3)
                && eic.Match(1, NormalizedByteCode.__ldc) && eic.GetConstantType(1) == ClassFile.ConstantType.Class
                && (eic.Match(2, NormalizedByteCode.__if_acmpeq) || eic.Match(2, NormalizedByteCode.__if_acmpne)))
            {
                RuntimeJavaType tw = eic.GetClassLiteral(1);
                if (tw.IsGhost || tw.IsGhostArray || tw.IsUnloadable || (tw.IsRemapped && tw.IsFinal && tw is RuntimeManagedJavaType))
                {
                    return false;
                }
                eic.Emitter.Emit(OpCodes.Callvirt, eic.Method.DeclaringType.Context.CompilerFactory.GetTypeMethod);
                eic.Emitter.Emit(OpCodes.Ldtoken, (tw.IsRemapped && tw.IsFinal) ? tw.TypeAsTBD : tw.TypeAsBaseType);
                eic.Emitter.Emit(OpCodes.Call, eic.Method.DeclaringType.Context.CompilerFactory.GetTypeFromHandleMethod);
                eic.PatchOpCode(1, NormalizedByteCode.__nop);
                return true;
            }
            return false;
        }

        private static bool Class_desiredAssertionStatus(EmitIntrinsicContext eic)
        {
            if (eic.MatchRange(-1, 2)
                && eic.Match(-1, NormalizedByteCode.__ldc))
            {
                RuntimeJavaType classLiteral = eic.GetClassLiteral(-1);
                if (!classLiteral.IsUnloadable && classLiteral.ClassLoader.RemoveAsserts)
                {
                    eic.Emitter.Emit(OpCodes.Pop);
                    eic.Emitter.EmitLdc_I4(0);
                    return true;
                }
            }
            return false;
        }

        private static bool IsSafeForGetClassOptimization(RuntimeJavaType tw)
        {
            // because of ghost arrays, we don't optimize if both types are either java.lang.Object or an array
            return tw != tw.Context.JavaBase.TypeOfJavaLangObject && !tw.IsArray;
        }

        private static bool Float_floatToRawIntBits(EmitIntrinsicContext eic)
        {
            EmitConversion(eic.Emitter, eic.Method.DeclaringType.Context.Resolver.ResolveRuntimeType("IKVM.Runtime.FloatConverter").AsReflection(), "ToInt");
            return true;
        }

        private static bool Float_intBitsToFloat(EmitIntrinsicContext eic)
        {
            EmitConversion(eic.Emitter, eic.Method.DeclaringType.Context.Resolver.ResolveRuntimeType("IKVM.Runtime.FloatConverter").AsReflection(), "ToFloat");
            return true;
        }

        private static bool Double_doubleToRawLongBits(EmitIntrinsicContext eic)
        {
            EmitConversion(eic.Emitter, eic.Method.DeclaringType.Context.Resolver.ResolveRuntimeType("IKVM.Runtime.DoubleConverter").AsReflection(), "ToLong");
            return true;
        }

        static bool Double_longBitsToDouble(EmitIntrinsicContext eic)
        {
            EmitConversion(eic.Emitter, eic.Method.DeclaringType.Context.Resolver.ResolveRuntimeType("IKVM.Runtime.DoubleConverter").AsReflection(), "ToDouble");
            return true;
        }

        static void EmitConversion(CodeEmitter ilgen, Type converterType, string method)
        {
            ilgen.Emit(OpCodes.Call, converterType.GetMethod(method));
        }

        // java.lang.Math.max/min(double|float) -> System.Math.Max/Min. Same semantics -- NaN if either operand is NaN,
        // and -0.0 orders below +0.0 -- since .NET Core 3.0's IEEE 754:2019 maximum/minimum, and the runtime lowers
        // them to one f64.max/f32.min instruction. OpenJDK's Java implementation spells both rules out with
        // Double.doubleToRawLongBits compares, which costs a call and several branches per use.
        static bool EmitMathMinMax(EmitIntrinsicContext eic, string name, Type operand)
        {
            var math = eic.Method.DeclaringType.Context.Resolver.ResolveCoreType(typeof(System.Math).FullName).AsReflection();
            var m = math.GetMethod(name, new[] { operand, operand });
            if (m == null)
                return false;
            eic.Emitter.Emit(OpCodes.Call, m);
            return true;
        }

        static bool Math_max_double(EmitIntrinsicContext eic) => EmitMathMinMax(eic, "Max", eic.Method.DeclaringType.Context.Types.Double);
        static bool Math_min_double(EmitIntrinsicContext eic) => EmitMathMinMax(eic, "Min", eic.Method.DeclaringType.Context.Types.Double);
        static bool Math_max_float(EmitIntrinsicContext eic) => EmitMathMinMax(eic, "Max", eic.Method.DeclaringType.Context.Types.Single);
        static bool Math_min_float(EmitIntrinsicContext eic) => EmitMathMinMax(eic, "Min", eic.Method.DeclaringType.Context.Types.Single);

        // java.lang.Math/StrictMath.sqrt -> System.Math.Sqrt, one f64.sqrt. IEEE 754's square root is correctly rounded,
        // as Java's must be, so the results are the same bits. JDK 8's StrictMath.sqrt was a native the runtime
        // implements so; JDK 24+'s is FdLibm.Sqrt, a bit-by-bit square root in Java.
        static bool Math_sqrt(EmitIntrinsicContext eic)
        {
            var math = eic.Method.DeclaringType.Context.Resolver.ResolveCoreType(typeof(System.Math).FullName).AsReflection();
            var m = math.GetMethod("Sqrt", new[] { eic.Method.DeclaringType.Context.Types.Double });
            if (m == null)
                return false;
            eic.Emitter.Emit(OpCodes.Call, m);
            return true;
        }

        // A static call to a core-library method taking one argument of the given type, or false if there is none (net472
        // has no BitOperations). Runtime compiler only, and only while JVM.MathIntrinsics (IKVM_MATH_INTRINSICS) has
        // <paramref name="bit"/>: 1 for floor / ceil, 2 for the bit counts.
        static bool EmitCoreCall(EmitIntrinsicContext eic, int bit, string typeName, string name, Type operand)
        {
#if IMPORTER || EXPORTER
            return false;
#else
            if ((JVM.MathIntrinsics & bit) == 0)
                return false;
            var t = eic.Method.DeclaringType.Context.Resolver.ResolveCoreType(typeName);
            var m = t?.AsReflection().GetMethod(name, new[] { operand });
            if (m == null)
                return false;
            eic.Emitter.Emit(OpCodes.Call, m);
            return true;
#endif
        }

        // java.lang.Math/StrictMath.floor and ceil -> System.Math.Floor / Ceiling, which the runtime lowers to one
        // f64.floor / f64.ceil. Both are IEEE 754 roundToIntegral toward -inf / +inf, exact, so the bits are Java's: NaN,
        // +-0.0, +-inf and integral values come back unchanged, and ceil(-0.5) is -0.0 on both. JDK 25's StrictMath.floor
        // and ceil are FdLibm's floorOrCeil, a bit-manipulating Java method (and Math.floor calls StrictMath.floor).
        static bool Math_floor(EmitIntrinsicContext eic) => EmitCoreCall(eic, 1, typeof(System.Math).FullName, "Floor", eic.Method.DeclaringType.Context.Types.Double);
        static bool Math_ceil(EmitIntrinsicContext eic) => EmitCoreCall(eic, 1, typeof(System.Math).FullName, "Ceiling", eic.Method.DeclaringType.Context.Types.Double);

        // java.lang.Integer/Long.numberOfTrailingZeros, numberOfLeadingZeros and bitCount -> System.Numerics.BitOperations,
        // which the runtime lowers to i32/i64 ctz, clz and popcnt. Same results, 0 included: TrailingZeroCount(0) and
        // LeadingZeroCount(0u) are 32 (64 for the long forms), as Java's. LeadingZeroCount and PopCount take the unsigned
        // type, the same stack value. Rint is left out: the runtime lowers Math.Round(double) only for a constant.
        const string BitOperations = "System.Numerics.BitOperations";
        static bool Integer_numberOfTrailingZeros(EmitIntrinsicContext eic) => EmitCoreCall(eic, 2, BitOperations, "TrailingZeroCount", eic.Method.DeclaringType.Context.Types.Int32);
        static bool Long_numberOfTrailingZeros(EmitIntrinsicContext eic) => EmitCoreCall(eic, 2, BitOperations, "TrailingZeroCount", eic.Method.DeclaringType.Context.Types.Int64);
        static bool Integer_numberOfLeadingZeros(EmitIntrinsicContext eic) => EmitCoreCall(eic, 2, BitOperations, "LeadingZeroCount", eic.Method.DeclaringType.Context.Types.UInt32);
        static bool Long_numberOfLeadingZeros(EmitIntrinsicContext eic) => EmitCoreCall(eic, 2, BitOperations, "LeadingZeroCount", eic.Method.DeclaringType.Context.Types.UInt64);
        static bool Integer_bitCount(EmitIntrinsicContext eic) => EmitCoreCall(eic, 2, BitOperations, "PopCount", eic.Method.DeclaringType.Context.Types.UInt32);
        static bool Long_bitCount(EmitIntrinsicContext eic) => EmitCoreCall(eic, 2, BitOperations, "PopCount", eic.Method.DeclaringType.Context.Types.UInt64);

        // java.lang.System.identityHashCode -> System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode, which the native
        // System.identityHashCode extern (Externs/java/lang/System.cs) calls anyway: the JIT inlines its lock-word read
        // where the call went through IKVM.Java's stub and the extern. Same value, null included (0). Runtime compiler only.
        static bool System_identityHashCode(EmitIntrinsicContext eic)
        {
#if IMPORTER || EXPORTER
            return false;
#else
            var helpers = eic.Method.DeclaringType.Context.Resolver.ResolveCoreType(typeof(System.Runtime.CompilerServices.RuntimeHelpers).FullName).AsReflection();
            var m = helpers.GetMethod("GetHashCode", new[] { eic.Method.DeclaringType.Context.Types.Object });
            if (m == null)
                return false;
            eic.Emitter.Emit(OpCodes.Call, m);
            return true;
#endif
        }

        /// <summary>
        /// Calls to System.arraycopy can be replaced with directly optimized versions.
        /// </summary>
        /// <param name="eic"></param>
        /// <returns></returns>
        static bool System_arraycopy(EmitIntrinsicContext eic)
        {
            // if the array arguments on the stack are of a known array type, we can redirect to an optimized version of arraycopy.
            var dst_type = eic.GetStackTypeWrapper(0, 2);
            var src_type = eic.GetStackTypeWrapper(0, 4);
            if (!dst_type.IsUnloadable && dst_type.IsArray && dst_type == src_type)
            {
                switch (dst_type.Name[1])
                {
                    case 'J':
                    case 'D':
                        eic.Emitter.Emit(OpCodes.Call, eic.Method.DeclaringType.Context.ByteCodeHelperMethods.arraycopy_primitive_8);
                        break;
                    case 'I':
                    case 'F':
                        eic.Emitter.Emit(OpCodes.Call, eic.Method.DeclaringType.Context.ByteCodeHelperMethods.arraycopy_primitive_4);
                        break;
                    case 'S':
                    case 'C':
                        eic.Emitter.Emit(OpCodes.Call, eic.Method.DeclaringType.Context.ByteCodeHelperMethods.arraycopy_primitive_2);
                        break;
                    case 'B':
                    case 'Z':
                        eic.Emitter.Emit(OpCodes.Call, eic.Method.DeclaringType.Context.ByteCodeHelperMethods.arraycopy_primitive_1);
                        break;
                    default:
                        // TODO once the verifier tracks actual types (i.e. it knows that
                        // a particular reference is the result of a "new" opcode) we can
                        // use the fast version if the exact destination type is known
                        // (in that case the "dst_type == src_type" above should
                        // be changed to "src_type.IsAssignableTo(dst_type)".
                        var elemtw = dst_type.ElementTypeWrapper;
                        // note that IsFinal returns true for array types, so we have to be careful!
                        if (elemtw.IsArray == false && elemtw.IsFinal)
                        {
                            eic.Emitter.Emit(OpCodes.Call, eic.Method.DeclaringType.Context.ByteCodeHelperMethods.arraycopy_fast);
                        }
                        else
                        {
                            eic.Emitter.Emit(OpCodes.Call, eic.Method.DeclaringType.Context.ByteCodeHelperMethods.arraycopy);
                        }
                        break;
                }
                return true;
            }
            else
            {
                return false;
            }
        }

        static bool AtomicReferenceFieldUpdater_newUpdater(EmitIntrinsicContext eic)
        {
            return AtomicReferenceFieldUpdaterEmitter.Emit(eic.Context, eic.Caller.DeclaringType, eic.Emitter, eic.ClassFile, eic.OpcodeIndex, eic.Code, eic.Flags);
        }

#if IMPORTER

        static bool Reflection_getCallerClass(EmitIntrinsicContext eic)
        {
            if (eic.Caller.HasCallerID)
            {
                int arg = eic.Caller.GetParametersForDefineMethod().Length - 1;
                if (!eic.Caller.IsStatic)
                {
                    arg++;
                }
                eic.Emitter.EmitLdarg(arg);
                RuntimeJavaMethod mw;
                if (MatchInvokeStatic(eic, 1, "java.lang.ClassLoader", "getClassLoader", "(Ljava.lang.Class;)Ljava.lang.ClassLoader;"))
                {
                    eic.PatchOpCode(1, NormalizedByteCode.__nop);
                    mw = eic.Context.TypeWrapper.Context.JavaBase.TypeOfIkvmInternalCallerID.GetMethod("getCallerClassLoader", "()Ljava.lang.ClassLoader;", false);
                }
                else
                {
                    mw = eic.Context.TypeWrapper.Context.JavaBase.TypeOfIkvmInternalCallerID.GetMethod("getCallerClass", "()Ljava.lang.Class;", false);
                }
                mw.Link();
                mw.EmitCallvirt(eic.Emitter);
                return true;
            }
            else if (RuntimeByteCodeJavaType.RequiresDynamicReflectionCallerClass(eic.ClassFile.Name, eic.Caller.Name, eic.Caller.Signature))
            {
                // since the non-intrinsic version of Reflection.getCallerClass() always throws an exception, we have to redirect to the dynamic version
                // (JDK 9+ has no getCallerClass(int); map.xml adds it to jdk.internal.reflect.Reflection)
                var getCallerClass = eic.Method.DeclaringType.GetMethod("getCallerClass", "(I)Ljava.lang.Class;", false);
                getCallerClass.Link();
                eic.Emitter.EmitLdc_I4(2);
                getCallerClass.EmitCall(eic.Emitter);
                return true;
            }
            else
            {
                eic.Context.TypeWrapper.ClassLoader.Diagnostics.ReflectionCallerClassRequiresCallerID(eic.ClassFile.Name, eic.Caller.Name, eic.Caller.Signature);
            }
            return false;
        }

        private static bool CallerID_getCallerID(EmitIntrinsicContext eic)
        {
            if (eic.Caller.HasCallerID)
            {
                int arg = eic.Caller.GetParametersForDefineMethod().Length - 1;
                if (!eic.Caller.IsStatic)
                {
                    arg++;
                }
                eic.Emitter.EmitLdarg(arg);
                return true;
            }
            else
            {
                throw new FatalCompilerErrorException(DiagnosticEvent.CallerIDRequiresHasCallerIDAnnotation());
            }
        }

#endif

        static bool Util_getInstanceTypeFromClass(EmitIntrinsicContext eic)
        {
            if (eic.MatchRange(-1, 2) && eic.Match(-1, NormalizedByteCode.__ldc))
            {
                var tw = eic.GetClassLiteral(-1);
                if (tw.IsUnloadable == false)
                {
                    eic.Emitter.Emit(OpCodes.Pop);
                    if (tw.IsRemapped && tw.IsFinal)
                        eic.Emitter.Emit(OpCodes.Ldtoken, tw.TypeAsTBD);
                    else
                        eic.Emitter.Emit(OpCodes.Ldtoken, tw.TypeAsBaseType);

                    eic.Emitter.Emit(OpCodes.Call, eic.Method.DeclaringType.Context.CompilerFactory.GetTypeFromHandleMethod);
                    return true;
                }
            }

            return false;
        }

#if IMPORTER

        static bool Class_getPrimitiveClass(EmitIntrinsicContext eic)
        {
            eic.Emitter.Emit(OpCodes.Pop);
            eic.Emitter.Emit(OpCodes.Ldnull);
            var mw = eic.Context.TypeWrapper.Context.JavaBase.TypeOfJavaLangClass.GetMethod("<init>", "(Lcli.System.Type;)V", false);
            mw.Link();
            mw.EmitNewobj(eic.Emitter);
            return true;
        }

#endif

        /// <summary>
        /// Replaces calls to ThreadLocal.new with the direct initialization of the ThreadLocal.
        /// </summary>
        /// <param name="eic"></param>
        /// <returns></returns>
        static bool ThreadLocal_new(EmitIntrinsicContext eic)
        {
            // it is only valid to replace a ThreadLocal instantiation by our ThreadStatic based version, if we can prove that the instantiation only happens once
            // (which is the case when we're in <clinit> and there aren't any branches that lead to the current position)
            if (eic.Caller.IsClassInitializer == false)
                return false;
            for (int i = 0; i <= eic.OpcodeIndex; i++)
                if ((eic.Flags[i] & InstructionFlags.BranchTarget) != 0)
                    return false;

            eic.Emitter.Emit(OpCodes.Newobj, eic.Context.DefineThreadLocalType());
            return true;
        }

        /// <summary>
        /// Replaces calls to Unsafe.ensureClassInitialized with direct calls to run the class constructor.
        /// </summary>
        /// <param name="eic"></param>
        /// <returns></returns>
        static bool Unsafe_ensureClassInitialized(EmitIntrinsicContext eic)
        {
            if (eic.MatchRange(-1, 2) && eic.Match(-1, NormalizedByteCode.__ldc))
            {
                var classLiteral = eic.GetClassLiteral(-1);
                if (classLiteral.IsUnloadable == false)
                {
                    eic.Emitter.Emit(OpCodes.Pop);
                    eic.Emitter.EmitNullCheck();
                    classLiteral.EmitRunClassConstructor(eic.Emitter);
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Returns true if the named Unsafe method reads a reference, which <see cref="Unsafe_getObjectVolatile"/> reads
        /// out of an array as the array's element type.
        /// </summary>
        internal static bool IsUnsafeArrayReferenceGet(string clazz, string name)
        {
            // must be kept in sync with the Unsafe_getObjectVolatile registrations
            return clazz switch
            {
                "sun.misc.Unsafe" => name == "getObjectVolatile",
                "jdk.internal.misc.Unsafe" => name is "getReference" or "getReferenceVolatile" or "getReferenceAcquire" or "getReferenceOpaque",
                _ => false,
            };
        }

        /// <summary>
        /// Returns true if the given <see cref="RuntimeJavaType"/> specifies an array type suitable for an unsafe operation.
        /// </summary>
        /// <param name="tw"></param>
        /// <returns></returns>
        internal static bool IsSupportedArrayTypeForUnsafeOperation(RuntimeJavaType tw)
        {
            return tw.IsArray && !tw.IsGhostArray && !tw.ElementTypeWrapper.IsPrimitive && !tw.ElementTypeWrapper.IsNonPrimitiveValueType;
        }

        /// <summary>
        /// Attempts to replace an invocation of Unsafe.putObject with an intrinsic implementation.
        /// </summary>
        /// <param name="eic"></param>
        /// <returns></returns>
        static bool Unsafe_putObject(EmitIntrinsicContext eic)
        {
            return Unsafe_putObjectImpl(eic, false);
        }

        /// <summary>
        /// Attempts to replace an invocation of Unsafe.putOrderedObject with an intrinsic implementation.
        /// </summary>
        /// <param name="eic"></param>
        /// <returns></returns>
        static bool Unsafe_putOrderedObject(EmitIntrinsicContext eic)
        {
            return Unsafe_putObjectImpl(eic, false);
        }

        /// <summary>
        /// Attempts to replace an invocation of Unsafe.putObjectVolatile with an intrinsic implementation.
        /// </summary>
        /// <param name="eic"></param>
        /// <returns></returns>
        static bool Unsafe_putObjectVolatile(EmitIntrinsicContext eic)
        {
            return Unsafe_putObjectImpl(eic, true);
        }

        /// <summary>
        /// wasm fork: is <paramref name="fw"/> a field whose stores IKVM_LAZY_VERIFY_STORES checks (an erased type)? Never
        /// in ikvmc, which links eagerly.
        /// </summary>
        static bool IsVerifiedErasedField(RuntimeJavaField fw)
        {
#if IMPORTER || EXPORTER
            return false;
#else
            return fw.FieldTypeWrapper.IsUnloadable && (JVM.LazyVerifyStores & 1) != 0;
#endif
        }

        /// <summary>
        /// Attempts to replace an invocation of an Unsafe put operation with an intrinsic implementation.
        /// </summary>
        /// <param name="eic"></param>
        /// <param name="isVolatile"></param>
        /// <returns></returns>
        static bool Unsafe_putObjectImpl(EmitIntrinsicContext eic, bool isVolatile)
        {
            var tw = eic.GetStackTypeWrapper(0, 2);

            // check for non-primitive array case
            if (IsSupportedArrayTypeForUnsafeOperation(tw) && eic.GetStackTypeWrapper(0, 0).IsAssignableTo(tw.ElementTypeWrapper))
            {
                var value = eic.Emitter.AllocTempLocal(tw.ElementTypeWrapper.TypeAsLocalOrStackType);
                var index = eic.Emitter.AllocTempLocal(tw.Context.Types.Int32);
                var array = eic.Emitter.AllocTempLocal(tw.TypeAsLocalOrStackType);

                // consume existing call site
                eic.Emitter.Emit(OpCodes.Stloc, value);
                eic.Emitter.Emit(OpCodes.Conv_Ovf_I4);
                eic.Emitter.Emit(OpCodes.Stloc, index);
                eic.Emitter.Emit(OpCodes.Stloc, array);
                EmitConsumeUnsafe(eic);

                // emit new call that sets the element by index
                eic.Emitter.Emit(OpCodes.Ldloc, array);
                eic.Emitter.Emit(OpCodes.Ldloc, index);
                EmitArrayIndexScale(eic, tw);
                eic.Emitter.Emit(OpCodes.Div);
                eic.Emitter.Emit(OpCodes.Ldloc, value);
                eic.Emitter.Emit(OpCodes.Stelem_Ref);

                if (isVolatile)
                    eic.Emitter.EmitMemoryBarrierKeep();   // the store has no volatile. prefix (CodeEmitter.EmitMemoryBarrierKeep)

                eic.Emitter.ReleaseTempLocal(array);
                eic.Emitter.ReleaseTempLocal(index);
                eic.Emitter.ReleaseTempLocal(value);
                eic.NonLeaf = false;
                return true;
            }

            if ((eic.Flags[eic.OpcodeIndex] & InstructionFlags.BranchTarget) != 0 || (eic.Flags[eic.OpcodeIndex - 1] & InstructionFlags.BranchTarget) != 0)
                return false;

            if ((eic.Match(-1, NormalizedByteCode.__aload) || eic.Match(-1, NormalizedByteCode.__aconst_null)) && eic.Match(-2, NormalizedByteCode.__getstatic))
            {
                var fw = GetUnsafeField(eic, eic.GetFieldref(-2));
                if (fw != null &&
                    (!fw.IsFinal || (!fw.IsStatic && eic.Caller.Name == "<init>") || (fw.IsStatic && eic.Caller.Name == "<clinit>")) &&
                    fw.IsAccessibleFrom(fw.DeclaringType, eic.Caller.DeclaringType, fw.DeclaringType) &&
                    eic.GetStackTypeWrapper(0, 0).IsAssignableTo(fw.FieldTypeWrapper) &&
                    // an erased field's store is checked (IKVM_LAZY_VERIFY_STORES): the runtime Unsafe path does it
                    // (RuntimeJavaField.CheckErasedStore), the raw stfld below would not
                    !IsVerifiedErasedField(fw) &&
                    (fw.IsStatic || fw.DeclaringType == eic.GetStackTypeWrapper(0, 2)))
                {
                    var value = eic.Emitter.AllocTempLocal(fw.FieldTypeWrapper.TypeAsLocalOrStackType);
                    eic.Emitter.Emit(OpCodes.Stloc, value);
                    eic.Emitter.Emit(OpCodes.Pop);      // discard offset field
                    if (fw.IsStatic)
                    {
                        eic.Emitter.Emit(OpCodes.Pop);  // discard object
                        EmitConsumeUnsafe(eic);
                    }
                    else
                    {
                        var target = eic.Emitter.AllocTempLocal(fw.DeclaringType.TypeAsLocalOrStackType);
                        eic.Emitter.Emit(OpCodes.Stloc, target);
                        EmitConsumeUnsafe(eic);
                        eic.Emitter.Emit(OpCodes.Ldloc, target);
                        eic.Emitter.ReleaseTempLocal(target);
                    }

                    eic.Emitter.Emit(OpCodes.Ldloc, value);
                    eic.Emitter.ReleaseTempLocal(value);

                    // note that we assume the CLR memory model where all writes are ordered,
                    // so we don't need a volatile store or a memory barrier and putOrderedObject
                    // is typically used with a volatile field, so to avoid the memory barrier,
                    // we don't use FieldWrapper.EmitSet(), but emit the store directly
                    eic.Emitter.Emit(fw.IsStatic ? OpCodes.Stsfld : OpCodes.Stfld, fw.GetField());
                    if (isVolatile)
                        eic.Emitter.EmitMemoryBarrierKeep();   // the store has no volatile. prefix (CodeEmitter.EmitMemoryBarrierKeep)

                    eic.NonLeaf = false;
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Replaces calls to Unsafe.getObjectVolatile against an array with inline code.
        /// </summary>
        /// <param name="eic"></param>
        /// <returns></returns>
        static bool Unsafe_getObjectVolatile(EmitIntrinsicContext eic)
        {
            // the check here must be kept in sync with the hack in MethodAnalyzer.AnalyzeTypeFlow()
            var tw = eic.GetStackTypeWrapper(0, 1);
            if (IsSupportedArrayTypeForUnsafeOperation(tw))
            {
                var offset = eic.Emitter.AllocTempLocal(tw.Context.Types.Int32);
                var target = eic.Emitter.AllocTempLocal(tw.TypeAsLocalOrStackType);

                // consume existing call site
                eic.Emitter.Emit(OpCodes.Conv_Ovf_I4);
                eic.Emitter.Emit(OpCodes.Stloc, offset);
                eic.Emitter.Emit(OpCodes.Stloc, target);
                EmitConsumeUnsafe(eic);

                // emit new call that gets the element by index
                eic.Emitter.Emit(OpCodes.Ldloc, target);
                eic.Emitter.Emit(OpCodes.Ldloc, offset);
                EmitArrayIndexScale(eic, tw);
                eic.Emitter.Emit(OpCodes.Div);
                eic.Emitter.Emit(OpCodes.Ldelema, tw.TypeAsLocalOrStackType.GetElementType());
                eic.Emitter.Emit(OpCodes.Volatile);
                eic.Emitter.Emit(OpCodes.Ldind_Ref);

                // remove the redundant checkcast that usually follows
                if (eic.Code[eic.OpcodeIndex + 1].NormalizedOpCode == NormalizedByteCode.__checkcast && tw.ElementTypeWrapper.IsAssignableTo(eic.ClassFile.GetConstantPoolClassType(eic.Code[eic.OpcodeIndex + 1].Arg1)))
                    eic.PatchOpCode(1, NormalizedByteCode.__nop);

                eic.Emitter.ReleaseTempLocal(target);
                eic.Emitter.ReleaseTempLocal(offset);
                eic.NonLeaf = false;
                return true;
            }

            return false;
        }

        // === off-heap (absolute-address) Unsafe scalar accessors ===
        // The raw address is a native pointer (a wasm linear-memory offset); off-heap memory is
        // never GC-managed, so the ldind/stind is GC-safe. The managed object+offset form (a base that is not
        // provably null) is the regular call, or with IKVM_UNSAFE_FAST & 2 a direct call of the extern that call ends in
        // (EmitUnsafeManagedCall); byte and boolean keep the regular call.

        // get<T>(Object o, long address): stack [Unsafe this(2)][Object o(1)][long address(0)].
        // Only fires when o is provably null (the off-heap form); else falls through.
        static bool EmitUnsafeOffHeapGet(EmitIntrinsicContext eic, OpCode ldind, string managed = null)
        {
            if (eic.GetStackTypeWrapper(0, 2) == eic.Context.Context.VerifierJavaTypeFactory.Null)
                return false; // unknown receiver
            if (eic.GetStackTypeWrapper(0, 1) != eic.Context.Context.VerifierJavaTypeFactory.Null)
                return managed != null && EmitUnsafeManagedCall(eic, managed); // managed object+offset form
            var addr = eic.Emitter.AllocTempLocal(eic.Method.DeclaringType.Context.Types.Int64);
            eic.Emitter.Emit(OpCodes.Stloc, addr);  // pop address
            eic.Emitter.Emit(OpCodes.Pop);          // pop null object
            EmitConsumeUnsafe(eic);                 // pop receiver
            eic.Emitter.Emit(OpCodes.Ldloc, addr);
            eic.Emitter.Emit(OpCodes.Conv_I);       // long -> native pointer
            eic.Emitter.Emit(ldind);
            eic.Emitter.ReleaseTempLocal(addr);
            eic.NonLeaf = false;
            return true;
        }

        // get<T>(long address): stack [Unsafe this(1)][long address(0)] -- always off-heap.
        static bool EmitUnsafeAbsGet(EmitIntrinsicContext eic, OpCode ldind)
        {
            if (eic.GetStackTypeWrapper(0, 1) == eic.Context.Context.VerifierJavaTypeFactory.Null)
                return false; // unknown receiver
            var addr = eic.Emitter.AllocTempLocal(eic.Method.DeclaringType.Context.Types.Int64);
            eic.Emitter.Emit(OpCodes.Stloc, addr);
            EmitConsumeUnsafe(eic);
            eic.Emitter.Emit(OpCodes.Ldloc, addr);
            eic.Emitter.Emit(OpCodes.Conv_I);
            eic.Emitter.Emit(ldind);
            eic.Emitter.ReleaseTempLocal(addr);
            eic.NonLeaf = false;
            return true;
        }

        // put<T>(Object o, long address, T value): stack [this(3)][o(2)][address(1)][value(0)].
        static bool EmitUnsafeOffHeapPut(EmitIntrinsicContext eic, Type valueType, OpCode stind, string managed = null)
        {
            if (eic.GetStackTypeWrapper(0, 3) == eic.Context.Context.VerifierJavaTypeFactory.Null)
                return false;
            if (eic.GetStackTypeWrapper(0, 2) != eic.Context.Context.VerifierJavaTypeFactory.Null)
                return managed != null && EmitUnsafeManagedCall(eic, managed); // managed object+offset form
            var val = eic.Emitter.AllocTempLocal(valueType);
            var addr = eic.Emitter.AllocTempLocal(eic.Method.DeclaringType.Context.Types.Int64);
            eic.Emitter.Emit(OpCodes.Stloc, val);   // pop value
            eic.Emitter.Emit(OpCodes.Stloc, addr);  // pop address
            eic.Emitter.Emit(OpCodes.Pop);          // pop null object
            EmitConsumeUnsafe(eic);                 // pop receiver
            eic.Emitter.Emit(OpCodes.Ldloc, addr);
            eic.Emitter.Emit(OpCodes.Conv_I);
            eic.Emitter.Emit(OpCodes.Ldloc, val);
            eic.Emitter.Emit(stind);
            eic.Emitter.ReleaseTempLocal(addr);
            eic.Emitter.ReleaseTempLocal(val);
            eic.NonLeaf = false;
            return true;
        }

        // put<T>(long address, T value): stack [this(2)][address(1)][value(0)] -- always off-heap.
        static bool EmitUnsafeAbsPut(EmitIntrinsicContext eic, Type valueType, OpCode stind)
        {
            if (eic.GetStackTypeWrapper(0, 2) == eic.Context.Context.VerifierJavaTypeFactory.Null)
                return false;
            var val = eic.Emitter.AllocTempLocal(valueType);
            var addr = eic.Emitter.AllocTempLocal(eic.Method.DeclaringType.Context.Types.Int64);
            eic.Emitter.Emit(OpCodes.Stloc, val);
            eic.Emitter.Emit(OpCodes.Stloc, addr);
            EmitConsumeUnsafe(eic);
            eic.Emitter.Emit(OpCodes.Ldloc, addr);
            eic.Emitter.Emit(OpCodes.Conv_I);
            eic.Emitter.Emit(OpCodes.Ldloc, val);
            eic.Emitter.Emit(stind);
            eic.Emitter.ReleaseTempLocal(addr);
            eic.Emitter.ReleaseTempLocal(val);
            eic.NonLeaf = false;
            return true;
        }

        /// <summary>
        /// IKVM_UNSAFE_FAST &amp; 2 (JVM.cs): the object+offset form of get/put&lt;T&gt;(Object, long[, T]) as one static call
        /// of ByteCodeHelper.<paramref name="name"/>, whose parameters are the virtual call's receiver and arguments in
        /// order, so the stack is consumed as it stands; it null-checks the receiver and calls the extern the virtual
        /// call ends in. Runtime compiler only: the core library is compiled before this existed and is not recompiled.
        /// </summary>
        static bool EmitUnsafeManagedCall(EmitIntrinsicContext eic, string name)
        {
#if IMPORTER || EXPORTER
            return false;
#else
            if (!JVM.UnsafeCallFast)
                return false;
            var helper = eic.Method.DeclaringType.Context.Resolver.ResolveRuntimeType("IKVM.Runtime.ByteCodeHelper").AsReflection().GetMethod(name);
            if (helper == null)
                return false;
            eic.Emitter.Emit(OpCodes.Call, helper);
            return true;
#endif
        }

        static bool Unsafe_getByteOffHeap(EmitIntrinsicContext eic) => EmitUnsafeOffHeapGet(eic, OpCodes.Ldind_I1);
        static bool Unsafe_getShortOffHeap(EmitIntrinsicContext eic) => EmitUnsafeOffHeapGet(eic, OpCodes.Ldind_I2, "UnsafeGetShort");
        static bool Unsafe_getIntOffHeap(EmitIntrinsicContext eic) => EmitUnsafeOffHeapGet(eic, OpCodes.Ldind_I4, "UnsafeGetInt");
        static bool Unsafe_getLongOffHeap(EmitIntrinsicContext eic) => EmitUnsafeOffHeapGet(eic, OpCodes.Ldind_I8, "UnsafeGetLong");
        static bool Unsafe_putByteOffHeap(EmitIntrinsicContext eic) => EmitUnsafeOffHeapPut(eic, eic.Method.DeclaringType.Context.Types.Int32, OpCodes.Stind_I1);
        static bool Unsafe_putShortOffHeap(EmitIntrinsicContext eic) => EmitUnsafeOffHeapPut(eic, eic.Method.DeclaringType.Context.Types.Int32, OpCodes.Stind_I2, "UnsafePutShort");
        static bool Unsafe_putIntOffHeap(EmitIntrinsicContext eic) => EmitUnsafeOffHeapPut(eic, eic.Method.DeclaringType.Context.Types.Int32, OpCodes.Stind_I4, "UnsafePutInt");
        static bool Unsafe_putLongOffHeap(EmitIntrinsicContext eic) => EmitUnsafeOffHeapPut(eic, eic.Method.DeclaringType.Context.Types.Int64, OpCodes.Stind_I8, "UnsafePutLong");

        static bool Unsafe_getByteAbs(EmitIntrinsicContext eic) => EmitUnsafeAbsGet(eic, OpCodes.Ldind_I1);
        static bool Unsafe_getShortAbs(EmitIntrinsicContext eic) => EmitUnsafeAbsGet(eic, OpCodes.Ldind_I2);
        static bool Unsafe_getIntAbs(EmitIntrinsicContext eic) => EmitUnsafeAbsGet(eic, OpCodes.Ldind_I4);
        static bool Unsafe_getLongAbs(EmitIntrinsicContext eic) => EmitUnsafeAbsGet(eic, OpCodes.Ldind_I8);
        static bool Unsafe_putByteAbs(EmitIntrinsicContext eic) => EmitUnsafeAbsPut(eic, eic.Method.DeclaringType.Context.Types.Int32, OpCodes.Stind_I1);
        static bool Unsafe_putShortAbs(EmitIntrinsicContext eic) => EmitUnsafeAbsPut(eic, eic.Method.DeclaringType.Context.Types.Int32, OpCodes.Stind_I2);
        static bool Unsafe_putIntAbs(EmitIntrinsicContext eic) => EmitUnsafeAbsPut(eic, eic.Method.DeclaringType.Context.Types.Int32, OpCodes.Stind_I4);
        static bool Unsafe_putLongAbs(EmitIntrinsicContext eic) => EmitUnsafeAbsPut(eic, eic.Method.DeclaringType.Context.Types.Int64, OpCodes.Stind_I8);

        static bool Unsafe_getFloatOffHeap(EmitIntrinsicContext eic) => EmitUnsafeOffHeapGet(eic, OpCodes.Ldind_R4, "UnsafeGetFloat");
        static bool Unsafe_getDoubleOffHeap(EmitIntrinsicContext eic) => EmitUnsafeOffHeapGet(eic, OpCodes.Ldind_R8, "UnsafeGetDouble");
        static bool Unsafe_putFloatOffHeap(EmitIntrinsicContext eic) => EmitUnsafeOffHeapPut(eic, eic.Method.DeclaringType.Context.Types.Single, OpCodes.Stind_R4, "UnsafePutFloat");
        static bool Unsafe_putDoubleOffHeap(EmitIntrinsicContext eic) => EmitUnsafeOffHeapPut(eic, eic.Method.DeclaringType.Context.Types.Double, OpCodes.Stind_R8, "UnsafePutDouble");
        static bool Unsafe_getFloatAbs(EmitIntrinsicContext eic) => EmitUnsafeAbsGet(eic, OpCodes.Ldind_R4);
        static bool Unsafe_getDoubleAbs(EmitIntrinsicContext eic) => EmitUnsafeAbsGet(eic, OpCodes.Ldind_R8);
        static bool Unsafe_putFloatAbs(EmitIntrinsicContext eic) => EmitUnsafeAbsPut(eic, eic.Method.DeclaringType.Context.Types.Single, OpCodes.Stind_R4);
        static bool Unsafe_putDoubleAbs(EmitIntrinsicContext eic) => EmitUnsafeAbsPut(eic, eic.Method.DeclaringType.Context.Types.Double, OpCodes.Stind_R8);

        /// <summary>
        /// Replaces a call to Unsafe.compareAndSwapObject with IL that directly conducts the operation.
        /// </summary>
        /// <param name="eic"></param>
        /// <returns></returns>
        static bool Unsafe_compareAndSwapObject(EmitIntrinsicContext eic)
        {
            var tw = eic.GetStackTypeWrapper(0, 3);

            // target object is an array type
            // convert offset to int32 index
            // directly compare/exchange value
            if (IsSupportedArrayTypeForUnsafeOperation(tw) &&
                eic.GetStackTypeWrapper(0, 0).IsAssignableTo(tw.ElementTypeWrapper) &&
                eic.GetStackTypeWrapper(0, 1).IsAssignableTo(tw.ElementTypeWrapper))
            {
                var type = tw.TypeAsLocalOrStackType.GetElementType();
                var update = eic.Emitter.AllocTempLocal(type);
                var expect = eic.Emitter.AllocTempLocal(type);
                var offset = eic.Emitter.AllocTempLocal(tw.Context.Types.Int32);
                var target = eic.Emitter.AllocTempLocal(tw.TypeAsLocalOrStackType);

                // consume existing call site
                eic.Emitter.Emit(OpCodes.Stloc, update);
                eic.Emitter.Emit(OpCodes.Stloc, expect);
                eic.Emitter.Emit(OpCodes.Conv_Ovf_I4);
                eic.Emitter.Emit(OpCodes.Stloc, offset);
                eic.Emitter.Emit(OpCodes.Stloc, target);
                EmitConsumeUnsafe(eic);

                // emit new call site
                eic.Emitter.Emit(OpCodes.Ldloc, target);
                eic.Emitter.Emit(OpCodes.Ldloc, offset);
                EmitArrayIndexScale(eic, tw);
                eic.Emitter.Emit(OpCodes.Div);
                eic.Emitter.Emit(OpCodes.Ldelema, type);
                eic.Emitter.Emit(OpCodes.Ldloc, update);
                eic.Emitter.Emit(OpCodes.Ldloc, expect);
                eic.Emitter.Emit(OpCodes.Call, AtomicReferenceFieldUpdaterEmitter.MakeCompareExchange(tw.Context, type));
                eic.Emitter.Emit(OpCodes.Ldloc, expect);
                eic.Emitter.Emit(OpCodes.Ceq);

                eic.Emitter.ReleaseTempLocal(target);
                eic.Emitter.ReleaseTempLocal(offset);
                eic.Emitter.ReleaseTempLocal(expect);
                eic.Emitter.ReleaseTempLocal(update);
                eic.NonLeaf = false;
                return true;
            }

            if ((eic.Flags[eic.OpcodeIndex] & InstructionFlags.BranchTarget) != 0 ||
                (eic.Flags[eic.OpcodeIndex - 1] & InstructionFlags.BranchTarget) != 0 ||
                (eic.Flags[eic.OpcodeIndex - 2] & InstructionFlags.BranchTarget) != 0)
                return false;

            if ((eic.Match(-1, NormalizedByteCode.__aload) || eic.Match(-1, NormalizedByteCode.__aconst_null)) &&
                (eic.Match(-2, NormalizedByteCode.__aload) || eic.Match(-2, NormalizedByteCode.__aconst_null)) &&
                eic.Match(-3, NormalizedByteCode.__getstatic))
            {
                var fw = GetUnsafeField(eic, eic.GetFieldref(-3));
                if (fw != null &&
                    fw.IsAccessibleFrom(fw.DeclaringType, eic.Caller.DeclaringType, fw.DeclaringType) &&
                    eic.GetStackTypeWrapper(0, 0).IsAssignableTo(fw.FieldTypeWrapper) &&
                    eic.GetStackTypeWrapper(0, 1).IsAssignableTo(fw.FieldTypeWrapper) &&
                    (fw.IsStatic || fw.DeclaringType == eic.GetStackTypeWrapper(0, 3)))
                {
                    var type = fw.FieldTypeWrapper.TypeAsLocalOrStackType;
                    var update = eic.Emitter.AllocTempLocal(type);
                    var expect = eic.Emitter.AllocTempLocal(type);
                    eic.Emitter.Emit(OpCodes.Stloc, update);
                    eic.Emitter.Emit(OpCodes.Stloc, expect);
                    eic.Emitter.Emit(OpCodes.Pop);          // discard index
                    if (fw.IsStatic)
                    {
                        eic.Emitter.Emit(OpCodes.Pop);      // discard obj
                        EmitConsumeUnsafe(eic);
                        eic.Emitter.Emit(OpCodes.Ldsflda, fw.GetField());
                    }
                    else
                    {
                        var obj = eic.Emitter.AllocTempLocal(eic.Caller.DeclaringType.TypeAsLocalOrStackType);
                        eic.Emitter.Emit(OpCodes.Stloc, obj);
                        EmitConsumeUnsafe(eic);
                        eic.Emitter.Emit(OpCodes.Ldloc, obj);
                        eic.Emitter.ReleaseTempLocal(obj);
                        eic.Emitter.Emit(OpCodes.Ldflda, fw.GetField());
                    }

                    eic.Emitter.Emit(OpCodes.Ldloc, update);
                    eic.Emitter.Emit(OpCodes.Ldloc, expect);
                    eic.Emitter.Emit(OpCodes.Call, AtomicReferenceFieldUpdaterEmitter.MakeCompareExchange(tw.Context, type));
                    eic.Emitter.Emit(OpCodes.Ldloc, expect);
                    eic.Emitter.Emit(OpCodes.Ceq);

                    eic.Emitter.ReleaseTempLocal(expect);
                    eic.Emitter.ReleaseTempLocal(update);
                    eic.NonLeaf = false;
                    return true;
                }
            }

            // stack layout at call site:
            // 4 Unsafe (receiver)
            // 3 Object (target)
            // 2 long (offset)
            // 1 Object (expect)
            // 0 Object (update)
            var twUnsafe = eic.GetStackTypeWrapper(0, 4);
            if (twUnsafe == eic.Context.Context.VerifierJavaTypeFactory.Null)
                return false;

            for (int i = 0; ; i--)
            {
                if ((eic.Flags[eic.OpcodeIndex + i] & InstructionFlags.BranchTarget) != 0)
                    return false;

                if (eic.GetStackTypeWrapper(i, 0) == twUnsafe)
                {
                    // the pattern we recognize is:
                    // aload
                    // getstatic <offset field>
                    if (eic.Match(i, NormalizedByteCode.__aload) &&
                        eic.GetStackTypeWrapper(i + 1, 0) == eic.Caller.DeclaringType &&
                        eic.Match(i + 1, NormalizedByteCode.__getstatic))
                    {
                        var fw = GetUnsafeField(eic, eic.GetFieldref(i + 1));
                        if (fw != null && !fw.IsStatic && fw.DeclaringType == eic.Caller.DeclaringType)
                        {
                            var update = eic.Emitter.AllocTempLocal(fw.FieldTypeWrapper.TypeAsLocalOrStackType);
                            var expect = eic.Emitter.AllocTempLocal(fw.FieldTypeWrapper.TypeAsLocalOrStackType);
                            var target = eic.Emitter.AllocTempLocal(eic.Caller.DeclaringType.TypeAsLocalOrStackType);

                            // consume existing call site
                            eic.Emitter.Emit(OpCodes.Stloc, update);
                            eic.Emitter.Emit(OpCodes.Stloc, expect);
                            eic.Emitter.Emit(OpCodes.Pop);          // discard offset
                            eic.Emitter.Emit(OpCodes.Stloc, target);
                            EmitConsumeUnsafe(eic);

                            // emit new call site
                            eic.Emitter.Emit(OpCodes.Ldloc, target);
                            eic.Emitter.Emit(OpCodes.Ldloc, expect);
                            eic.Emitter.Emit(OpCodes.Ldloc, update);
                            fw.EmitUnsafeCompareAndSwap(eic.Emitter);

                            eic.Emitter.ReleaseTempLocal(target);
                            eic.Emitter.ReleaseTempLocal(expect);
                            eic.Emitter.ReleaseTempLocal(update);
                            eic.NonLeaf = false;
                            return true;
                        }
                    }

                    return false;
                }
            }
        }

        /// <summary>
        /// Replaces calls to Unsafe.getAndSetObject against an array with inline code.
        /// </summary>
        /// <param name="eic"></param>
        /// <returns></returns>
        static bool Unsafe_getAndSetObject(EmitIntrinsicContext eic)
        {
            var tw = eic.GetStackTypeWrapper(0, 2);
            if (IsSupportedArrayTypeForUnsafeOperation(tw) && eic.GetStackTypeWrapper(0, 0).IsAssignableTo(tw.ElementTypeWrapper))
            {
                var type = tw.TypeAsLocalOrStackType.GetElementType();
                var newValue = eic.Emitter.AllocTempLocal(type);
                var offset = eic.Emitter.AllocTempLocal(tw.Context.Types.Int32);
                var target = eic.Emitter.AllocTempLocal(tw.TypeAsLocalOrStackType);

                // consume existing call site
                eic.Emitter.Emit(OpCodes.Stloc, newValue);
                eic.Emitter.Emit(OpCodes.Conv_Ovf_I4);
                eic.Emitter.Emit(OpCodes.Stloc, offset);
                eic.Emitter.Emit(OpCodes.Stloc, target);
                EmitConsumeUnsafe(eic);

                // emit new call
                eic.Emitter.Emit(OpCodes.Ldloc, target);
                eic.Emitter.Emit(OpCodes.Ldloc, offset);
                EmitArrayIndexScale(eic, tw);
                eic.Emitter.Emit(OpCodes.Div);
                eic.Emitter.Emit(OpCodes.Ldelema, type);
                eic.Emitter.Emit(OpCodes.Ldloc, newValue);
                eic.Emitter.Emit(OpCodes.Call, MakeExchange(tw.Context, type));

                eic.Emitter.ReleaseTempLocal(target);
                eic.Emitter.ReleaseTempLocal(offset);
                eic.Emitter.ReleaseTempLocal(newValue);
                eic.NonLeaf = false;
                return true;
            }

            return false;
        }

        /// <summary>
        /// Replaces a call to Unsafe.compareAndSwapInt with IL that directly conducts the operation.
        /// </summary>
        /// <param name="eic"></param>
        /// <returns></returns>
        static bool Unsafe_compareAndSwapInt(EmitIntrinsicContext eic)
        {
            // stack layout at call site:
            // 4 Unsafe (receiver)
            // 3 Object (obj)
            // 2 long (offset)
            // 1 int (expect)
            // 0 int (update)

            var twUnsafe = eic.GetStackTypeWrapper(0, 4);
            if (twUnsafe == eic.Context.Context.VerifierJavaTypeFactory.Null)
                return false;

            for (int i = 0; ; i--)
            {
                if ((eic.Flags[eic.OpcodeIndex + i] & InstructionFlags.BranchTarget) != 0)
                    return false;

                if (eic.GetStackTypeWrapper(i, 0) == twUnsafe)
                {
                    // the pattern we recognize is:
                    // aload
                    // getstatic <offset field>
                    if (eic.Match(i, NormalizedByteCode.__aload) &&
                        eic.GetStackTypeWrapper(i + 1, 0) == eic.Caller.DeclaringType &&
                        eic.Match(i + 1, NormalizedByteCode.__getstatic))
                    {
                        var fw = GetUnsafeField(eic, eic.GetFieldref(i + 1));
                        if (fw != null && !fw.IsStatic && fw.DeclaringType == eic.Caller.DeclaringType)
                        {
                            var update = eic.Emitter.AllocTempLocal(eic.Method.DeclaringType.Context.Types.Int32);
                            var expect = eic.Emitter.AllocTempLocal(eic.Method.DeclaringType.Context.Types.Int32);
                            var target = eic.Emitter.AllocTempLocal(eic.Caller.DeclaringType.TypeAsLocalOrStackType);

                            eic.Emitter.Emit(OpCodes.Stloc, update);
                            eic.Emitter.Emit(OpCodes.Stloc, expect);
                            eic.Emitter.Emit(OpCodes.Pop); // discard offset
                            eic.Emitter.Emit(OpCodes.Stloc, target);
                            EmitConsumeUnsafe(eic);
                            eic.Emitter.Emit(OpCodes.Ldloc, target);
                            eic.Emitter.Emit(OpCodes.Ldloc, expect);
                            eic.Emitter.Emit(OpCodes.Ldloc, update);
                            fw.EmitUnsafeCompareAndSwap(eic.Emitter);

                            eic.Emitter.ReleaseTempLocal(target);
                            eic.Emitter.ReleaseTempLocal(expect);
                            eic.Emitter.ReleaseTempLocal(update);
                            eic.NonLeaf = false;
                            return true;
                        }
                    }

                    return false;
                }
            }
        }

        private static bool Unsafe_getAndAddInt(EmitIntrinsicContext eic)
        {
            // stack layout at call site:
            // 3 Unsafe (receiver)
            // 2 Object (obj)
            // 1 long (offset)
            // 0 int (delta)
            RuntimeJavaType twUnsafe = eic.GetStackTypeWrapper(0, 3);
            if (twUnsafe == eic.Context.Context.VerifierJavaTypeFactory.Null)
            {
                return false;
            }
            for (int i = 0; ; i--)
            {
                if ((eic.Flags[eic.OpcodeIndex + i] & InstructionFlags.BranchTarget) != 0)
                {
                    return false;
                }
                if (eic.GetStackTypeWrapper(i, 0) == twUnsafe)
                {
                    // the pattern we recognize is:
                    // aload_0 
                    // getstatic <offset field>
                    if (eic.Match(i, NormalizedByteCode.__aload, 0)
                        && eic.Match(i + 1, NormalizedByteCode.__getstatic))
                    {
                        RuntimeJavaField fw = GetUnsafeField(eic, eic.GetFieldref(i + 1));
                        if (fw != null && !fw.IsStatic && fw.DeclaringType == eic.Caller.DeclaringType)
                        {
                            CodeEmitterLocal delta = eic.Emitter.AllocTempLocal(eic.Method.DeclaringType.Context.Types.Int32);
                            eic.Emitter.Emit(OpCodes.Stloc, delta);
                            eic.Emitter.Emit(OpCodes.Pop);          // discard offset
                            eic.Emitter.Emit(OpCodes.Pop);          // discard obj
                            EmitConsumeUnsafe(eic);
                            eic.Emitter.Emit(OpCodes.Ldarg_0);
                            eic.Emitter.Emit(OpCodes.Ldflda, fw.GetField());
                            eic.Emitter.Emit(OpCodes.Ldloc, delta);
                            eic.Emitter.Emit(OpCodes.Call, twUnsafe.Context.InterlockedMethods.AddInt32);
                            eic.Emitter.Emit(OpCodes.Ldloc, delta);
                            eic.Emitter.Emit(OpCodes.Sub);
                            eic.Emitter.ReleaseTempLocal(delta);
                            eic.NonLeaf = false;
                            return true;
                        }
                    }
                    return false;
                }
            }
        }

        /// <summary>
        /// Replaces a call to Unsafe.getAndAddLong on a field of the caller's own class with an interlocked add (as
        /// <see cref="Unsafe_getAndAddInt"/> for int).
        /// </summary>
        static bool Unsafe_getAndAddLong(EmitIntrinsicContext eic)
        {
            // stack layout at call site:
            // 3 Unsafe (receiver)
            // 2 Object (obj)
            // 1 long (offset)
            // 0 long (delta)
            var twUnsafe = eic.GetStackTypeWrapper(0, 3);
            if (twUnsafe == eic.Context.Context.VerifierJavaTypeFactory.Null)
                return false;

            for (int i = 0; ; i--)
            {
                if ((eic.Flags[eic.OpcodeIndex + i] & InstructionFlags.BranchTarget) != 0)
                    return false;

                if (eic.GetStackTypeWrapper(i, 0) == twUnsafe)
                {
                    // the pattern we recognize is:
                    // aload_0
                    // getstatic <offset field>
                    if (eic.Match(i, NormalizedByteCode.__aload, 0) && eic.Match(i + 1, NormalizedByteCode.__getstatic))
                    {
                        var fw = GetUnsafeField(eic, eic.GetFieldref(i + 1));
                        if (fw != null && !fw.IsStatic && fw.DeclaringType == eic.Caller.DeclaringType && fw.FieldTypeWrapper == eic.Context.Context.PrimitiveJavaTypeFactory.LONG)
                        {
                            var delta = eic.Emitter.AllocTempLocal(eic.Method.DeclaringType.Context.Types.Int64);
                            eic.Emitter.Emit(OpCodes.Stloc, delta);
                            eic.Emitter.Emit(OpCodes.Pop);          // discard offset
                            eic.Emitter.Emit(OpCodes.Pop);          // discard obj
                            EmitConsumeUnsafe(eic);
                            eic.Emitter.Emit(OpCodes.Ldarg_0);
                            eic.Emitter.Emit(OpCodes.Ldflda, fw.GetField());
                            eic.Emitter.Emit(OpCodes.Ldloc, delta);
                            eic.Emitter.Emit(OpCodes.Call, twUnsafe.Context.InterlockedMethods.AddInt64);
                            eic.Emitter.Emit(OpCodes.Ldloc, delta);
                            eic.Emitter.Emit(OpCodes.Sub);
                            eic.Emitter.ReleaseTempLocal(delta);
                            eic.NonLeaf = false;
                            return true;
                        }
                    }

                    return false;
                }
            }
        }

        /// <summary>
        /// Replaces a call to Unsafe.compareAndSwapLong with IL that directly conducts the operation.
        /// </summary>
        /// <param name="eic"></param>
        /// <returns></returns>
        static bool Unsafe_compareAndSwapLong(EmitIntrinsicContext eic)
        {
            // stack layout at call site:
            // 4 Unsafe (receiver)
            // 3 Object (obj)
            // 2 long (offset)
            // 1 long (expect)
            // 0 long (update)

            var twUnsafe = eic.GetStackTypeWrapper(0, 4);
            if (twUnsafe == eic.Context.Context.VerifierJavaTypeFactory.Null)
                return false;

            for (int i = 0; ; i--)
            {
                if ((eic.Flags[eic.OpcodeIndex + i] & InstructionFlags.BranchTarget) != 0)
                    return false;

                if (eic.GetStackTypeWrapper(i, 0) == twUnsafe)
                {
                    // the pattern we recognize is:
                    // aload
                    // getstatic <offset field>
                    if (eic.Match(i, NormalizedByteCode.__aload) &&
                        eic.GetStackTypeWrapper(i + 1, 0) == eic.Caller.DeclaringType &&
                        eic.Match(i + 1, NormalizedByteCode.__getstatic))
                    {
                        var fw = GetUnsafeField(eic, eic.GetFieldref(i + 1));
                        if (fw != null && !fw.IsStatic && fw.DeclaringType == eic.Caller.DeclaringType)
                        {
                            var update = eic.Emitter.AllocTempLocal(eic.Method.DeclaringType.Context.Types.Int64);
                            var expect = eic.Emitter.AllocTempLocal(eic.Method.DeclaringType.Context.Types.Int64);
                            var target = eic.Emitter.AllocTempLocal(eic.Caller.DeclaringType.TypeAsLocalOrStackType);

                            // consume existing call site
                            eic.Emitter.Emit(OpCodes.Stloc, update);
                            eic.Emitter.Emit(OpCodes.Stloc, expect);
                            eic.Emitter.Emit(OpCodes.Pop);          // discard offset
                            eic.Emitter.Emit(OpCodes.Stloc, target);
                            EmitConsumeUnsafe(eic);

                            // emit new call site
                            eic.Emitter.Emit(OpCodes.Ldloc, target);
                            eic.Emitter.Emit(OpCodes.Ldloc, expect);
                            eic.Emitter.Emit(OpCodes.Ldloc, update);
                            fw.EmitUnsafeCompareAndSwap(eic.Emitter);

                            eic.Emitter.ReleaseTempLocal(expect);
                            eic.Emitter.ReleaseTempLocal(update);
                            eic.NonLeaf = false;
                            return true;
                        }
                    }

                    return false;
                }
            }
        }

        internal static MethodInfo MakeExchange(RuntimeContext context, Type type)
        {
            return context.InterlockedMethods.ExchangeOfT.MakeGenericMethod(type);
        }

        static void EmitConsumeUnsafe(EmitIntrinsicContext eic)
        {
#if IMPORTER
            if (eic.Caller.DeclaringType.ClassLoader == eic.Context.TypeWrapper.Context.JavaBase.TypeOfJavaLangObject.ClassLoader)
            {
                // we're compiling the core library (which is obviously trusted), so we don't need to check
                // if we really have an Unsafe instance
                eic.Emitter.Emit(OpCodes.Pop);
            }
            else
#endif
            {
                eic.Emitter.EmitNullCheck();
            }
        }

        static RuntimeJavaField GetUnsafeField(EmitIntrinsicContext eic, ClassFile.ConstantPoolItemFieldref field)
        {
            if (eic.Caller.DeclaringType.ClassLoader != eic.Method.DeclaringType.Context.JavaBase.TypeOfJavaLangObject.ClassLoader)
            {
                // this code does not solve the general problem and assumes non-hostile, well behaved static initializers
                // so we only support the core class library
                return null;
            }

            // the field offset field must be a static field inside the current class
            // (we don't need to check that the field is static, because the caller already ensured that)
            if (field.GetField().DeclaringType == eic.Caller.DeclaringType)
            {
                // now look inside the static initializer to see if we can found out what field it refers to
                foreach (var method in eic.ClassFile.Methods)
                {
                    if (method.IsClassInitializer)
                    {
                        // TODO should we first verify the method?
                        // TODO should we attempt to make sure the field is definitely assigned (and only once)?

                        // TODO special case/support the pattern used by:
                        //  - java.util.concurrent.atomic.AtomicMarkableReference
                        //  - java.util.concurrent.atomic.AtomicStampedReference
                        //  - java.util.concurrent.locks.AbstractQueuedLongSynchronizer

                        /*
						 *  ldc_w test
						 *  astore_0
						 *  ...
						 *  getstatic <Field test sun/misc/Unsafe UNSAFE>
						 *  aload_0 | ldc <Class>
						 *  ldc "next"
						 *  invokevirtual <Method java/lang/Class getDeclaredField(Ljava/lang/String;)Ljava/lang/reflect/Field;>
						 *  invokevirtual <Method sun/misc/Unsafe objectFieldOffset(Ljava/lang/reflect/Field;)J>
						 *  putstatic <Field test long nextOffset>
						 */
                        for (int i = 0; i < method.Instructions.Length; i++)
                        {
                            if (method.Instructions[i].NormalizedOpCode == NormalizedByteCode.__putstatic &&
                                eic.ClassFile.GetFieldref(method.Instructions[i].Arg1) == field)
                            {
                                /*
                                 * JDK 9+ (jdk.internal.misc.Unsafe):
                                 *  getstatic <Field test jdk/internal/misc/Unsafe U>
                                 *  ldc <Class>
                                 *  ldc "next"
                                 *  invokevirtual <Method jdk/internal/misc/Unsafe objectFieldOffset(Ljava/lang/Class;Ljava/lang/String;)J>
                                 *  putstatic <Field test long nextOffset>
                                 */
                                if (i >= 4 &&
                                    MatchInvokeVirtual(eic, ref method.Instructions[i - 1], "jdk.internal.misc.Unsafe", "objectFieldOffset", "(Ljava.lang.Class;Ljava.lang.String;)J") &&
                                    MatchLdc(eic, ref method.Instructions[i - 2], ClassFile.ConstantType.String) &&
                                    MatchLdc(eic, ref method.Instructions[i - 3], ClassFile.ConstantType.Class) &&
                                    method.Instructions[i - 4].NormalizedOpCode == NormalizedByteCode.__getstatic && eic.ClassFile.GetFieldref(method.Instructions[i - 4].Arg1).Signature == "Ljdk.internal.misc.Unsafe;")
                                {
                                    if (eic.ClassFile.GetConstantPoolClassType(method.Instructions[i - 3].Arg1) != eic.Caller.DeclaringType)
                                        return null;

                                    return GetUniqueField(eic.Caller.DeclaringType, eic.ClassFile.GetConstantPoolConstantString(method.Instructions[i - 2].Arg1));
                                }

                                if ((MatchInvokeVirtual(eic, ref method.Instructions[i - 1], "sun.misc.Unsafe", "objectFieldOffset", "(Ljava.lang.reflect.Field;)J") ||
                                    MatchInvokeVirtual(eic, ref method.Instructions[i - 1], "jdk.internal.misc.Unsafe", "objectFieldOffset", "(Ljava.lang.reflect.Field;)J")) &&
                                    MatchInvokeVirtual(eic, ref method.Instructions[i - 2], "java.lang.Class", "getDeclaredField", "(Ljava.lang.String;)Ljava.lang.reflect.Field;") &&
                                    MatchLdc(eic, ref method.Instructions[i - 3], ClassFile.ConstantType.String) &&
                                    (method.Instructions[i - 4].NormalizedOpCode == NormalizedByteCode.__aload || method.Instructions[i - 4].NormalizedOpCode == NormalizedByteCode.__ldc) &&
                                    method.Instructions[i - 5].NormalizedOpCode == NormalizedByteCode.__getstatic &&
                                    (eic.ClassFile.GetFieldref(method.Instructions[i - 5].Arg1).Signature == "Lsun.misc.Unsafe;" || eic.ClassFile.GetFieldref(method.Instructions[i - 5].Arg1).Signature == "Ljdk.internal.misc.Unsafe;"))
                                {
                                    if (method.Instructions[i - 4].NormalizedOpCode == NormalizedByteCode.__ldc)
                                    {
                                        if (eic.ClassFile.GetConstantPoolClassType(method.Instructions[i - 4].Arg1) == eic.Caller.DeclaringType)
                                        {
                                            var fieldName = eic.ClassFile.GetConstantPoolConstantString(method.Instructions[i - 3].Arg1);
                                            RuntimeJavaField fw = null;
                                            foreach (var fw1 in eic.Caller.DeclaringType.GetFields())
                                            {
                                                if (fw1.Name == fieldName)
                                                {
                                                    if (fw == null)
                                                    {
                                                        fw = fw1;
                                                    }
                                                    else
                                                    {
                                                        // duplicate name
                                                        return null;
                                                    }
                                                }
                                            }

                                            return fw;
                                        }

                                        return null;
                                    }

                                    // search backward for the astore that corresponds to the aload (of the class object)
                                    for (int j = i - 6; j > 0; j--)
                                    {
                                        if (method.Instructions[j].NormalizedOpCode == NormalizedByteCode.__astore &&
                                            method.Instructions[j].Arg1 == method.Instructions[i - 4].Arg1 &&
                                            MatchLdc(eic, ref method.Instructions[j - 1], ClassFile.ConstantType.Class) &&
                                            eic.ClassFile.GetConstantPoolClassType(method.Instructions[j - 1].Arg1) == eic.Caller.DeclaringType)
                                        {
                                            var fieldName = eic.ClassFile.GetConstantPoolConstantString(method.Instructions[i - 3].Arg1);
                                            RuntimeJavaField fw = null;
                                            foreach (var fw1 in eic.Caller.DeclaringType.GetFields())
                                            {
                                                if (fw1.Name == fieldName)
                                                {
                                                    if (fw == null)
                                                    {
                                                        fw = fw1;
                                                    }
                                                    else
                                                    {
                                                        // duplicate name
                                                        return null;
                                                    }
                                                }
                                            }

                                            return fw;
                                        }
                                    }

                                    break;
                                }
                            }
                        }

                        break;
                    }
                }
            }

            return null;
        }

        /// <summary>
        /// The field of the type with the given name, or null if there is none or more than one.
        /// </summary>
        static RuntimeJavaField GetUniqueField(RuntimeJavaType type, string name)
        {
            RuntimeJavaField fw = null;
            foreach (var fw1 in type.GetFields())
            {
                if (fw1.Name == name)
                {
                    if (fw != null)
                        return null;

                    fw = fw1;
                }
            }

            return fw;
        }

        static bool MatchInvokeVirtual(EmitIntrinsicContext eic, ref Instruction instr, string clazz, string name, string sig)
        {
            return MatchInvoke(eic, ref instr, NormalizedByteCode.__invokevirtual, clazz, name, sig);
        }

        static bool MatchInvokeStatic(EmitIntrinsicContext eic, int offset, string clazz, string name, string sig)
        {
            return MatchInvoke(eic, ref eic.Code[eic.OpcodeIndex + offset], NormalizedByteCode.__invokestatic, clazz, name, sig);
        }

        static bool MatchInvoke(EmitIntrinsicContext eic, ref Instruction instr, NormalizedByteCode opcode, string clazz, string name, string sig)
        {
            if (instr.NormalizedOpCode == opcode)
            {
                var method = eic.ClassFile.GetMethodref(instr.Arg1);
                return method.Class == clazz && method.Name == name && method.Signature == sig;
            }

            return false;
        }

        static bool MatchLdc(EmitIntrinsicContext eic, ref Instruction instr, ClassFile.ConstantType constantType)
        {
            return (instr.NormalizedOpCode == NormalizedByteCode.__ldc || instr.NormalizedOpCode == NormalizedByteCode.__ldc_nothrow) && eic.ClassFile.GetConstantPoolConstantType(instr.NormalizedArg1) == constantType;
        }

    }

}
