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
using System.Collections.Generic;
using System.Diagnostics;

using IKVM.Attributes;
using IKVM.CoreLib.Diagnostics;
using System.Text;



#if IMPORTER
using IKVM.Reflection;
using IKVM.Reflection.Emit;
using IKVM.Tools.Importer;

using Type = IKVM.Reflection.Type;
using ProtectionDomain = System.Object;
#else
using System.Reflection;
using System.Reflection.Emit;

using ProtectionDomain = java.security.ProtectionDomain;
#endif

namespace IKVM.Runtime
{

#if IMPORTER
    abstract partial class RuntimeByteCodeJavaType : RuntimeJavaType
#else
#pragma warning disable 628 // don't complain about protected members in sealed type
    sealed partial class RuntimeByteCodeJavaType : RuntimeJavaType
#endif
    {

#if IMPORTER == false && NETCOREAPP

        static readonly PropertyInfo MetadataTokenInternalPropertyInfo = typeof(MethodBuilder).GetProperty("MetadataTokenInternal", BindingFlags.Instance | BindingFlags.NonPublic);

#endif

#if IMPORTER
        protected readonly ImportClassLoader classLoader;
#else
        protected readonly RuntimeClassLoader classLoader;
#endif
        volatile DynamicImpl impl;
        readonly RuntimeJavaType baseTypeWrapper;
        readonly RuntimeJavaType[] interfaces;
        readonly string sourceFileName;
        readonly string nestHostName;
        readonly string[] nestMemberNames;
        readonly int classFileVersion;
        readonly string[] permittedSubclassNames;
        readonly RecordComponentInfo[] recordComponents;
#if !IMPORTER
        byte[][] lineNumberTables;
#endif
        MethodBase automagicSerializationCtor;

        RuntimeJavaType LoadTypeWrapper(RuntimeClassLoader classLoader, ProtectionDomain pd, ClassFile.ConstantPoolItemClass clazz)
        {
            // check for patched constant pool items
            var tw = clazz.GetClassType();
            if (tw == null || tw == classLoader.Context.VerifierJavaTypeFactory.Null)
                tw = classLoader.TryLoadClassByName(clazz.Name);
            if (tw == null)
                throw new NoClassDefFoundError(clazz.Name);

            CheckMissing(this, tw);
            classLoader.CheckPackageAccess(tw, pd);
            return tw;
        }

        private static void CheckMissing(RuntimeJavaType prev, RuntimeJavaType tw)
        {
#if IMPORTER
            do
            {
                RuntimeUnloadableJavaType missing = tw as RuntimeUnloadableJavaType;
                if (missing != null)
                {
                    Type mt = ReflectUtil.GetMissingType(missing.MissingType);
                    if (mt.Assembly.__IsMissing)
                    {
                        throw new FatalCompilerErrorException(DiagnosticEvent.MissingBaseTypeReference(mt.FullName, mt.Assembly.FullName));
                    }

                    throw new FatalCompilerErrorException(DiagnosticEvent.MissingBaseType(mt.FullName, mt.Assembly.FullName, prev.TypeAsBaseType.FullName, prev.TypeAsBaseType.Module.Name));
                }
                foreach (RuntimeJavaType iface in tw.Interfaces)
                {
                    CheckMissing(tw, iface);
                }
                prev = tw;
                tw = tw.BaseTypeWrapper;
            }
            while (tw != null);
#endif
        }

#if IMPORTER
        internal RuntimeByteCodeJavaType(RuntimeJavaType host, ClassFile f, ImportClassLoader classLoader, ProtectionDomain pd)
#else
        internal RuntimeByteCodeJavaType(RuntimeJavaType host, ClassFile f, RuntimeClassLoader classLoader, ProtectionDomain pd)
#endif
            : base(classLoader.Context, f.IsInternal ? TypeFlags.InternalAccess : host != null ? TypeFlags.Anonymous : TypeFlags.None, f.Modifiers, f.Name)
        {
            Profiler.Count("RuntimeByteCodeJavaType");
            this.classLoader = classLoader;
            this.sourceFileName = f.SourceFileAttribute;
            this.nestHostName = f.NestHost;
            this.nestMemberNames = f.NestMembers;
            this.classFileVersion = f.MajorVersion | (f.MinorVersion << 16);
#if EMITTERS
            this.constantVarHandles = VarHandleIntrinsics.Scan(f);
#endif
            this.permittedSubclassNames = f.PermittedSubclasses;
            this.recordComponents = f.RecordComponents;

#if !IMPORTER
            // HotSpot resolves the superinterfaces while it parses the class and the superclass afterwards
            // (ClassFileParser::parse_interfaces, then post_process_parsed_stream), which a loader observes as the order
            // of its loadClass calls; checked on JDK 17 and 25. ikvmc keeps its order.
            this.interfaces = LoadInterfaces(f, classLoader, pd);
#endif

            if (f.IsInterface)
            {
                // interfaces can't "override" final methods in object
                foreach (ClassFile.Method method in f.Methods)
                {
                    RuntimeJavaMethod mw;
                    if (method.IsVirtual
                        && (mw = Context.JavaBase.TypeOfJavaLangObject.GetMethod(method.Name, method.Signature, false)) != null
                        && mw.IsVirtual
                        && mw.IsFinal)
                    {
                        throw new VerifyError("class " + f.Name + " overrides final method " + method.Name + "." + method.Signature);
                    }
                }
            }
            else
            {
                this.baseTypeWrapper = LoadTypeWrapper(classLoader, pd, f.SuperClass);
                if (!BaseTypeWrapper.IsAccessibleFrom(this))
                {
                    throw new IllegalAccessError("Class " + f.Name + " cannot access its superclass " + BaseTypeWrapper.Name);
                }
                if (BaseTypeWrapper.IsFinal)
                {
                    throw new VerifyError("Class " + f.Name + " extends final class " + BaseTypeWrapper.Name);
                }
                if (BaseTypeWrapper.IsInterface)
                {
                    throw new IncompatibleClassChangeError("Class " + f.Name + " has interface " + BaseTypeWrapper.Name + " as superclass");
                }
                CheckPermittedSubclass(BaseTypeWrapper);
                if (BaseTypeWrapper.TypeAsTBD == Context.Types.Delegate)
                {
                    throw new VerifyError(BaseTypeWrapper.Name + " cannot be used as a base class");
                }
                // NOTE defining value types, enums is not supported in IKVM v1
                if (BaseTypeWrapper.TypeAsTBD == Context.Types.ValueType || BaseTypeWrapper.TypeAsTBD == Context.Types.Enum)
                {
                    throw new VerifyError("Defining value types in Java is not implemented in IKVM v1");
                }
                if (IsDelegate)
                {
                    VerifyDelegate(f);
                }
            }

#if IMPORTER
            this.interfaces = LoadInterfaces(f, classLoader, pd);
#endif

            impl = new JavaTypeImpl(host, f, this);
        }

#if IMPORTER
        RuntimeJavaType[] LoadInterfaces(ClassFile f, ImportClassLoader classLoader, ProtectionDomain pd)
#else
        RuntimeJavaType[] LoadInterfaces(ClassFile f, RuntimeClassLoader classLoader, ProtectionDomain pd)
#endif
        {
            ClassFile.ConstantPoolItemClass[] interfaces = f.Interfaces;
            var result = new RuntimeJavaType[interfaces.Length];
            for (int i = 0; i < interfaces.Length; i++)
            {
                RuntimeJavaType iface = LoadTypeWrapper(classLoader, pd, interfaces[i]);
                if (!iface.IsAccessibleFrom(this))
                {
                    throw new IllegalAccessError("Class " + f.Name + " cannot access its superinterface " + iface.Name);
                }
                if (!iface.IsInterface)
                {
                    throw new IncompatibleClassChangeError("Implementing class");
                }
                CheckPermittedSubclass(iface);
                result[i] = iface;
            }

            return result;
        }

        private void VerifyDelegate(ClassFile f)
        {
            if (!f.IsFinal)
            {
                throw new VerifyError("Delegate must be final");
            }
            ClassFile.Method invoke = null;
            ClassFile.Method beginInvoke = null;
            ClassFile.Method endInvoke = null;
            ClassFile.Method constructor = null;
            foreach (ClassFile.Method m in f.Methods)
            {
                if (m.Name == "Invoke")
                {
                    if (invoke != null)
                    {
                        throw new VerifyError("Delegate may only have a single Invoke method");
                    }
                    invoke = m;
                }
                else if (m.Name == "BeginInvoke")
                {
                    if (beginInvoke != null)
                    {
                        throw new VerifyError("Delegate may only have a single BeginInvoke method");
                    }
                    beginInvoke = m;
                }
                else if (m.Name == "EndInvoke")
                {
                    if (endInvoke != null)
                    {
                        throw new VerifyError("Delegate may only have a single EndInvoke method");
                    }
                    endInvoke = m;
                }
                else if (m.Name == "<init>")
                {
                    if (constructor != null)
                    {
                        throw new VerifyError("Delegate may only have a single constructor");
                    }
                    constructor = m;
                }
                else if (m.IsNative)
                {
                    throw new VerifyError("Delegate may not have any native methods besides Invoke, BeginInvoke and EndInvoke");
                }
            }
            if (invoke == null || constructor == null)
            {
                throw new VerifyError("Delegate must have a constructor and an Invoke method");
            }
            if (!invoke.IsPublic || !invoke.IsNative || invoke.IsFinal || invoke.IsStatic)
            {
                throw new VerifyError("Delegate Invoke method must be a public native non-final instance method");
            }
            if ((beginInvoke != null && endInvoke == null) || (beginInvoke == null && endInvoke != null))
            {
                throw new VerifyError("Delegate must have both BeginInvoke and EndInvoke or neither");
            }
            if (!constructor.IsPublic)
            {
                throw new VerifyError("Delegate constructor must be public");
            }
            if (constructor.Instructions.Length < 3
                || constructor.Instructions[0].NormalizedOpCode != NormalizedByteCode.__aload
                || constructor.Instructions[0].NormalizedArg1 != 0
                || constructor.Instructions[1].NormalizedOpCode != NormalizedByteCode.__invokespecial
                || constructor.Instructions[2].NormalizedOpCode != NormalizedByteCode.__return)
            {
                throw new VerifyError("Delegate constructor must be empty");
            }
            if (f.Fields.Length != 0)
            {
                throw new VerifyError("Delegate may not declare any fields");
            }
            var iface = classLoader.TryLoadClassByName(f.Name + RuntimeManagedJavaType.DelegateInterfaceSuffix);
            DelegateInnerClassCheck(iface != null);
            DelegateInnerClassCheck(iface.IsInterface);
            DelegateInnerClassCheck(iface.IsPublic);
            DelegateInnerClassCheck(iface.ClassLoader == classLoader);
            RuntimeJavaMethod[] methods = iface.GetMethods();
            DelegateInnerClassCheck(methods.Length == 1 && methods[0].Name == "Invoke");
            if (methods[0].Signature != invoke.Signature)
            {
                throw new VerifyError("Delegate Invoke method signature must be identical to inner interface Invoke method signature");
            }
            if (iface.Interfaces.Length != 0)
            {
                throw new VerifyError("Delegate inner interface may not extend any interfaces");
            }
            if (constructor.Signature != "(" + iface.SigName + ")V")
            {
                throw new VerifyError("Delegate constructor must take a single argument of type inner Method interface");
            }
            if (beginInvoke != null && beginInvoke.Signature != invoke.Signature.Substring(0, invoke.Signature.IndexOf(')')) + "Lcli.System.AsyncCallback;Ljava.lang.Object;)Lcli.System.IAsyncResult;")
            {
                throw new VerifyError("Delegate BeginInvoke method has incorrect signature");
            }
            if (endInvoke != null && endInvoke.Signature != "(Lcli.System.IAsyncResult;)" + invoke.Signature.Substring(invoke.Signature.IndexOf(')') + 1))
            {
                throw new VerifyError("Delegate EndInvoke method has incorrect signature");
            }
        }

        private static void DelegateInnerClassCheck(bool cond)
        {
            if (!cond)
            {
                throw new VerifyError("Delegate must have a public inner interface named Method with a single method named Invoke");
            }
        }

        private bool IsDelegate
        {
            get
            {
                RuntimeJavaType baseTypeWrapper = BaseTypeWrapper;
                return baseTypeWrapper != null && baseTypeWrapper.TypeAsTBD == Context.Types.MulticastDelegate;
            }
        }

        internal sealed override RuntimeJavaType BaseTypeWrapper
        {
            get { return baseTypeWrapper; }
        }

        internal override RuntimeClassLoader ClassLoader => classLoader;

        internal override string NestHostName => nestHostName;

        internal override int ClassFileVersion => classFileVersion;

#if EMITTERS

        readonly System.Collections.Generic.Dictionary<string, VarHandleIntrinsics.Spec> constantVarHandles;

        /// <summary>
        /// What the static initializer makes the named static final VarHandle field, if it is a constant one.
        /// </summary>
        internal VarHandleIntrinsics.Spec GetConstantVarHandle(string name) => constantVarHandles != null && constantVarHandles.TryGetValue(name, out var spec) ? spec : null;

#endif

        RuntimeJavaType hiddenNestmateOf;

        internal override RuntimeJavaType HiddenNestmateOf => hiddenNestmateOf;

        /// <summary>
        /// Makes this hidden class a nestmate of the given class (its lookup class), as it is defined.
        /// </summary>
        internal void SetHiddenNestmateOf(RuntimeJavaType type) => hiddenNestmateOf = type;

        internal override bool ListsNestMember(string name) => nestMemberNames != null && Array.IndexOf(nestMemberNames, name) >= 0;

        internal override string[] NestMemberNames => nestMemberNames;

        internal override bool IsSealed => permittedSubclassNames != null;

        internal override bool PermitsSubclass(string name) => permittedSubclassNames == null || Array.IndexOf(permittedSubclassNames, name) >= 0;

        internal override string[] PermittedSubclassNames => permittedSubclassNames;

        internal override RecordComponentInfo[] RecordComponents => recordComponents;

        /// <summary>
        /// Rejects this class if the direct supertype is sealed and does not permit it (JVMS 5.3.5): a permitted
        /// subclass is named by its PermittedSubclasses attribute and is in the same run-time module. Modules are not
        /// modelled, so that is taken to be the same class loader -- which is weaker than the JVMS for classes in an
        /// unnamed module, which must also share the run-time package, but which a named module needs: the JDK seals
        /// java.base types across packages (java.lang.constant.ClassDesc, java.security.DEREncodable, ...).
        /// </summary>
        void CheckPermittedSubclass(RuntimeJavaType supertype)
        {
            if (supertype.IsSealed && (supertype.PermitsSubclass(Name) == false || IsSameClassLoader(supertype) == false))
                throw new IncompatibleClassChangeError("class " + Name + " cannot inherit from sealed class " + supertype.Name);
        }

        bool IsSameClassLoader(RuntimeJavaType other)
        {
#if IMPORTER
            // several targets of a -sharedclassloader compilation each have an ImportClassLoader for the one loader
            if (ClassLoader is ImportClassLoader importer)
                return importer.IsEquivalentTo(other.ClassLoader);
#endif
            return ClassLoader == other.ClassLoader;
        }

        internal override Modifiers ReflectiveModifiers
        {
            get
            {
                return impl.ReflectiveModifiers;
            }
        }

        internal override RuntimeJavaType[] Interfaces
        {
            get
            {
                return interfaces;
            }
        }

        internal override RuntimeJavaType[] InnerClasses
        {
            get
            {
                return impl.InnerClasses;
            }
        }

        internal override RuntimeJavaType DeclaringTypeWrapper
        {
            get
            {
                return impl.DeclaringTypeWrapper;
            }
        }

        internal override Type TypeAsTBD
        {
            get
            {
                return impl.Type;
            }
        }

        internal override void Finish()
        {
#if !FIRST_PASS && !IMPORTER && !EXPORTER
            // see ByteCodeHelper.InRelinkDrain: refused before anything changes, so this type is untouched
            if (ByteCodeHelper.InRelinkDrain && impl is not FinishedTypeImpl)
            {
                System.Threading.Interlocked.Increment(ref LazyBodyStats.DrainFinishRefused);
                throw new ByteCodeHelper.RelinkDrainRefusal("relink drain may not finish " + Name);
            }
#endif
            // we don't need locking, because Finish is Thread safe
            impl = impl.Finish();
        }

        /// <summary>
        /// The superinterfaces initializing <paramref name="type"/> must initialize first (JLS 12.4.2 step 7, HotSpot's
        /// initialize_super_interfaces): depth first over its direct interfaces in declaration order, those that declare a
        /// non-static, non-abstract method -- and have a class initializer, since initializing one without is not
        /// observable. Null for an interface (only a class initializes its superinterfaces) or when there are none. Only
        /// interfaces whose class initializer trigger a class can call (<see cref="CanInitializeWithClass"/>). The static
        /// compiler does it for class images, whose classes behave as if they were compiled at run time.
        /// </summary>
        internal static List<RuntimeJavaType> GetSuperInterfacesToInitialize(RuntimeJavaType type)
        {
#if IMPORTER
            if (type.IsInterface || type.ClassLoader is not IKVM.Tools.Importer.ImportClassLoader { IsClassImage: true })
                return null;
#else
            if (JVM.InitSuperInterfaces == false || type.IsInterface || type.ClassLoader is RuntimeAssemblyClassLoader)
                return null;
#endif

            List<RuntimeJavaType> list = null;
            CollectSuperInterfacesToInitialize(type, type.ClassLoader, ref list);
            return list;
        }

        /// <summary>
        /// Whether the interface can be initialized with a class of <paramref name="loader"/>: one of the shared dynamic module
        /// or of a class image, which the static compiler sees as the image it compiles or one it refers to. The others,
        /// java.base's above all, only extend their like, so that their methods need not be loaded to find out about them.
        /// </summary>
        static bool CanInitializeWithClass(RuntimeJavaType iface, RuntimeClassLoader loader)
        {
#if IMPORTER
            return iface.ClassLoader == loader || ((IKVM.Tools.Importer.ImportClassLoader)loader).SharesLoaderWith(iface.ClassLoader);
#else
            return iface is RuntimeByteCodeJavaType or RuntimeManagedByteCodeJavaType && iface.ClassLoader is not RuntimeAssemblyClassLoader;
#endif
        }

        /// <summary>
        /// Whether it has a class initializer trigger, and any class can call that.
        /// </summary>
        static bool HasInitializerTrigger(RuntimeJavaType iface)
        {
#if IMPORTER
            return iface.HasStaticInitializer;
#else
            return iface is RuntimeManagedByteCodeJavaType compiled ? compiled.HasPublicStaticInitializer : iface.HasStaticInitializer;
#endif
        }

        static void CollectSuperInterfacesToInitialize(RuntimeJavaType type, RuntimeClassLoader loader, ref List<RuntimeJavaType> list)
        {
            foreach (var iface in type.Interfaces)
            {
                if (CanInitializeWithClass(iface, loader) == false)
                    continue;

                if (HasNonStaticConcreteMethods(iface, loader))
                    CollectSuperInterfacesToInitialize(iface, loader, ref list);

                if (HasInitializerTrigger(iface) && DeclaresNonStaticConcreteMethods(iface) && (list == null || list.Contains(iface) == false))
                    (list ??= new List<RuntimeJavaType>()).Add(iface);
            }
        }

        static bool DeclaresNonStaticConcreteMethods(RuntimeJavaType iface)
        {
            foreach (var mw in iface.GetMethods())
                if (mw.DeclaringType == iface && mw.IsStatic == false && mw.IsAbstract == false && mw.IsConstructor == false && mw.IsClassInitializer == false && mw is not RuntimeMirandaJavaMethod)
                    return true;

            return false;
        }

        static bool HasNonStaticConcreteMethods(RuntimeJavaType iface, RuntimeClassLoader loader)
        {
            if (DeclaresNonStaticConcreteMethods(iface))
                return true;

            foreach (var superInterface in iface.Interfaces)
                if (CanInitializeWithClass(superInterface, loader) && HasNonStaticConcreteMethods(superInterface, loader))
                    return true;

            return false;
        }

#if !FIRST_PASS && !EXPORTER

        // wasm fork: HotSpot verifier loads (VerifierLoads). Collected while the first generation of each method
        // compiles, published when the class finishes, pending until the first link point.
        VerifierLoads.Builder verifierLoadBuilder;

        /// <summary>
        /// Adds the verifier loads of a method compiled while this class finishes. Only the finishing thread calls it.
        /// </summary>
        internal void AddVerifierLoads(VerifierLoads.Builder pairs)
        {
            (verifierLoadBuilder ??= new VerifierLoads.Builder()).AddRange(pairs);
        }

#endif

#if IMPORTER

        /// <summary>
        /// The collected verifier loads as a <see cref="IKVM.Attributes.VerifierLoadsAttribute"/> says them.
        /// </summary>
        internal void EmitVerifierLoads(TypeBuilder typeBuilder)
        {
            if (verifierLoadBuilder == null)
                return;

            var types = new List<int>();
            var names = new List<string>();
            foreach (var pair in verifierLoadBuilder.ToArray())
            {
                types.Add(Number(pair.Target));
                types.Add(Number(pair.Source));
            }

            Context.AttributeHelper.SetVerifierLoads(typeBuilder, types.ToArray(), names.ToArray());

            int Number(string name)
            {
                if (name == null)
                    return 0;

                if (classLoader.TryLoadClassByName(name) is { IsUnloadable: false } type)
                    return ((ModuleBuilder)typeBuilder.Module).GetTypeToken(type.TypeAsBaseType).Token;

                names.Add(UnicodeUtil.EscapeInvalidSurrogates(name));
                return -names.Count;
            }
        }

#endif

#if !FIRST_PASS && !IMPORTER && !EXPORTER

        VerifierLoads.Pair[] pendingVerifierLoads;
        int verifierLinkState;

        /// <summary>
        /// Makes the collected verifier loads pending. Called by the finish before the finished type is published, so a
        /// link point that sees the class finished also sees its loads.
        /// </summary>
        internal void PublishVerifierLoads()
        {
            var builder = verifierLoadBuilder;
            verifierLoadBuilder = null;
            if (builder == null || builder.Count == 0)
                return;

            System.Threading.Interlocked.Add(ref LazyBodyStats.VerifyPairs, builder.Count);
            System.Threading.Interlocked.Increment(ref LazyBodyStats.VerifyTypes);
            System.Threading.Volatile.Write(ref pendingVerifierLoads, builder.ToArray());
        }

        internal override void LinkForVerification(int reason)
        {
            if (JVM.VerifyLoads == false || System.Threading.Volatile.Read(ref verifierLinkState) != 0 || classLoader.LinksLazily == false)
                return;

            // not finished yet: nothing published, and the link point that finishes it comes back here
            if (impl is not FinishedTypeImpl)
                return;

            // the relink drain may not call a Java class loader (ByteCodeHelper.InRelinkDrain); keep them pending
            if (ByteCodeHelper.InRelinkDrain)
            {
                if (System.Threading.Volatile.Read(ref pendingVerifierLoads) != null)
                    System.Threading.Interlocked.Increment(ref LazyBodyStats.VerifyDrainRefused);

                return;
            }

            if (System.Threading.Interlocked.CompareExchange(ref verifierLinkState, 1, 0) != 0)
                return;

            // HotSpot links the superclass and the superinterfaces before the class itself
            BaseTypeWrapper?.LinkForVerification(reason);
            foreach (var iface in interfaces)
                iface.LinkForVerification(reason);

            var pairs = System.Threading.Interlocked.Exchange(ref pendingVerifierLoads, null);
            if (pairs != null)
                VerifierLoads.Drain(this, pairs, reason);
        }

#endif

        internal void CreateStep1()
        {
            ((JavaTypeImpl)impl).CreateStep1();
        }

        internal void CreateStep2()
        {
            ((JavaTypeImpl)impl).CreateStep2();
        }

        private bool IsSerializable
        {
            get
            {
                return this.IsSubTypeOf(Context.JavaBase.TypeOfJavaIoSerializable);
            }
        }

        static bool CheckRequireOverrideStub(RuntimeJavaMethod mw1, RuntimeJavaMethod mw2)
        {
            if (mw1.HasCallerID != mw2.HasCallerID)
                return true;

            // TODO this is too late to generate LinkageErrors so we need to figure this out earlier
            if (!TypesMatchForOverride(mw1.ReturnType, mw2.ReturnType))
                return true;

            var args1 = mw1.GetParameters();
            var args2 = mw2.GetParameters();
            if (args1.Length != args2.Length)
                return true;

            for (int i = 0; i < args1.Length; i++)
                if (!TypesMatchForOverride(args1[i], args2[i]))
                    return true;

            return false;
        }

        static bool TypesMatchForOverride(RuntimeJavaType tw1, RuntimeJavaType tw2)
        {
            if (tw1 == tw2)
                return true;
            else if (tw1.IsUnloadable && tw2.IsUnloadable)
                return ((RuntimeUnloadableJavaType)tw1).CustomModifier == ((RuntimeUnloadableJavaType)tw2).CustomModifier;
            else
                return false;
        }

        void GenerateOverrideStub(TypeBuilder typeBuilder, RuntimeJavaMethod baseMethod, MethodInfo target, RuntimeJavaMethod targetMethod)
        {
            Debug.Assert(!baseMethod.HasCallerID);

            var overrideStub = baseMethod.GetDefineMethodHelper().DefineMethod(this, typeBuilder, "__<overridestub>" + baseMethod.DeclaringType.Name + "::" + baseMethod.Name, MethodAttributes.Private | MethodAttributes.Virtual | MethodAttributes.NewSlot | MethodAttributes.Final);
            typeBuilder.DefineMethodOverride(overrideStub, (MethodInfo)baseMethod.GetMethod());

            var stubargs = baseMethod.GetParameters();
            var targetArgs = targetMethod.GetParameters();
            var ilgen = Context.CodeEmitterFactory.Create(overrideStub);
            ilgen.Emit(OpCodes.Ldarg_0);

            for (int i = 0; i < targetArgs.Length; i++)
            {
                ilgen.EmitLdarg(i + 1);
                ConvertStubArg(stubargs[i], targetArgs[i], ilgen);
            }

            if (target != null)
                ilgen.Emit(OpCodes.Callvirt, target);
            else
                targetMethod.EmitCallvirt(ilgen);

            ConvertStubArg(targetMethod.ReturnType, baseMethod.ReturnType, ilgen);
            ilgen.Emit(OpCodes.Ret);
            ilgen.DoEmit();
        }

        static void ConvertStubArg(RuntimeJavaType src, RuntimeJavaType dst, CodeEmitter ilgen)
        {
            if (src != dst)
            {
                if (dst.IsUnloadable)
                {
                    if (!src.IsUnloadable && (src.IsGhost || src.IsNonPrimitiveValueType))
                    {
                        src.EmitConvSignatureTypeToStackType(ilgen);
                    }
                }
                else if (dst.IsGhost || dst.IsNonPrimitiveValueType)
                {
                    dst.EmitConvStackTypeToSignatureType(ilgen, null);
                }
                else
                {
                    dst.EmitCheckcast(ilgen);
                }
            }
        }

        static void GetParameterNamesFromMP(ClassFile.Method m, string[] parameterNames)
        {
            var methodParameters = m.MethodParameters;
            if (methodParameters != null)
            {
                for (int i = 0, count = Math.Min(parameterNames.Length, methodParameters.Length); i < count; i++)
                {
                    if (parameterNames[i] == null)
                    {
                        parameterNames[i] = methodParameters[i].name;
                    }
                }
            }
        }

        protected static void GetParameterNamesFromLVT(ClassFile.Method m, string[] parameterNames)
        {
            var localVars = m.LocalVariableTableAttribute;
            if (localVars != null)
            {
                for (int i = m.IsStatic ? 0 : 1, pos = 0; i < m.ArgMap.Length; i++)
                {
                    // skip double & long fillers
                    if (m.ArgMap[i] != -1)
                    {
                        if (parameterNames[pos] == null)
                        {
                            for (int j = 0; j < localVars.Length; j++)
                            {
                                if (localVars[j].index == i)
                                {
                                    parameterNames[pos] = localVars[j].name;
                                    break;
                                }
                            }
                        }

                        pos++;
                    }
                }
            }
        }

        protected static void GetParameterNamesFromSig(string sig, string[] parameterNames)
        {
            var names = new List<string>();
            for (int i = 1; sig[i] != ')'; i++)
            {
                if (sig[i] == 'L')
                {
                    i++;
                    int end = sig.IndexOf(';', i);
                    names.Add(GetParameterName(sig.Substring(i, end - i)));
                    i = end;
                }
                else if (sig[i] == '[')
                {
                    while (sig[++i] == '[') ;
                    if (sig[i] == 'L')
                    {
                        i++;
                        int end = sig.IndexOf(';', i);
                        names.Add(GetParameterName(sig.Substring(i, end - i)) + "arr");
                        i = end;
                    }
                    else
                    {
                        switch (sig[i])
                        {
                            case 'B':
                            case 'Z':
                                names.Add("barr");
                                break;
                            case 'C':
                                names.Add("charr");
                                break;
                            case 'S':
                                names.Add("sarr");
                                break;
                            case 'I':
                                names.Add("iarr");
                                break;
                            case 'J':
                                names.Add("larr");
                                break;
                            case 'F':
                                names.Add("farr");
                                break;
                            case 'D':
                                names.Add("darr");
                                break;
                        }
                    }
                }
                else
                {
                    switch (sig[i])
                    {
                        case 'B':
                        case 'Z':
                            names.Add("b");
                            break;
                        case 'C':
                            names.Add("ch");
                            break;
                        case 'S':
                            names.Add("s");
                            break;
                        case 'I':
                            names.Add("i");
                            break;
                        case 'J':
                            names.Add("l");
                            break;
                        case 'F':
                            names.Add("f");
                            break;
                        case 'D':
                            names.Add("d");
                            break;
                    }
                }
            }

            for (int i = 0; i < parameterNames.Length; i++)
                if (parameterNames[i] == null)
                    parameterNames[i] = names[i];
        }

        protected static ParameterBuilder[] GetParameterBuilders(MethodBuilder mb, int parameterCount, string[] parameterNames)
        {
            var parameterBuilders = new ParameterBuilder[parameterCount];
            Dictionary<string, int> clashes = null;
            for (int i = 0; i < parameterBuilders.Length; i++)
            {
                string name = null;
                if (parameterNames != null && parameterNames[i] != null)
                {
                    name = parameterNames[i];
                    if (Array.IndexOf(parameterNames, name, i + 1) >= 0 || (clashes != null && clashes.ContainsKey(name)))
                    {
                        clashes ??= new Dictionary<string, int>();

                        int clash = 1;
                        if (clashes.ContainsKey(name))
                            clash = clashes[name] + 1;

                        clashes[name] = clash;
                        name += clash;
                    }
                }
                parameterBuilders[i] = mb.DefineParameter(i + 1, ParameterAttributes.None, name);
            }
            return parameterBuilders;
        }

        static string GetParameterName(string type)
        {
            if (type == "java.lang.String")
            {
                return "str";
            }
            else if (type == "java.lang.Object")
            {
                return "obj";
            }
            else
            {
                var sb = new ValueStringBuilder(type.Length);
                for (int i = type.LastIndexOf('.') + 1; i < type.Length; i++)
                    if (char.IsUpper(type, i))
                        sb.Append(char.ToLower(type[i]));

                return sb.ToString();
            }
        }

#if IMPORTER

        protected abstract void AddMapXmlFields(ref RuntimeJavaField[] fields);

        protected abstract bool EmitMapXmlMethodPrologueAndOrBody(CodeEmitter ilgen, ClassFile f, ClassFile.Method m);

        protected abstract void EmitMapXmlMetadata(TypeBuilder typeBuilder, ClassFile classFile, RuntimeJavaField[] fields, RuntimeJavaMethod[] methods);

        protected abstract MethodBuilder DefineGhostMethod(TypeBuilder typeBuilder, string name, MethodAttributes attribs, RuntimeJavaMethod mw);

        protected abstract void FinishGhost(TypeBuilder typeBuilder, RuntimeJavaMethod[] methods);

        protected abstract void FinishGhostStep2();

        protected abstract TypeBuilder DefineGhostType(string mangledTypeName, TypeAttributes typeAttribs);

#endif // IMPORTER

        private bool IsPInvokeMethod(ClassFile.Method m)
        {
#if IMPORTER
            Dictionary<string, IKVM.Tools.Importer.MapXml.Class> mapxml = classLoader.GetMapXmlClasses();
            if (mapxml != null)
            {
                IKVM.Tools.Importer.MapXml.Class clazz;
                if (mapxml.TryGetValue(this.Name, out clazz) && clazz.Methods != null)
                {
                    foreach (IKVM.Tools.Importer.MapXml.Method method in clazz.Methods)
                    {
                        if (method.Name == m.Name && method.Sig == m.Signature)
                        {
                            if (method.Attributes != null)
                            {
                                foreach (IKVM.Tools.Importer.MapXml.Attribute attr in method.Attributes)
                                {
                                    if (Context.StaticCompiler.GetType(classLoader, attr.Type) == Context.Resolver.ResolveCoreType(typeof(System.Runtime.InteropServices.DllImportAttribute).FullName).AsReflection())
                                    {
                                        return true;
                                    }
                                }
                            }
                            break;
                        }
                    }
                }
            }
#endif
            if (m.Annotations != null)
            {
                foreach (object[] annot in m.Annotations)
                {
                    if ("Lcli/System/Runtime/InteropServices/DllImportAttribute$Annotation;".Equals(annot[1]))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        internal override MethodBase LinkMethod(RuntimeJavaMethod mw)
        {
            mw.AssertLinked();
            return impl.LinkMethod(mw);
        }

        internal override FieldInfo LinkField(RuntimeJavaField fw)
        {
            fw.AssertLinked();
            return impl.LinkField(fw);
        }

        internal override void EmitRunClassConstructor(CodeEmitter ilgen)
        {
            impl.EmitRunClassConstructor(ilgen);
        }

        internal override string GetGenericSignature()
        {
            return impl.GetGenericSignature();
        }

        internal override string GetGenericMethodSignature(RuntimeJavaMethod method)
        {
            var methods = GetMethods();
            for (int i = 0; i < methods.Length; i++)
                if (methods[i] == method)
                    return impl.GetGenericMethodSignature(i);

            Debug.Fail("Unreachable code");
            return null;
        }

        internal override string GetGenericFieldSignature(RuntimeJavaField field)
        {
            var fields = GetFields();
            for (int i = 0; i < fields.Length; i++)
                if (fields[i] == field)
                    return impl.GetGenericFieldSignature(i);

            Debug.Fail("Unreachable code");
            return null;
        }

        internal override MethodParametersEntry[] GetMethodParameters(RuntimeJavaMethod method)
        {
            var methods = GetMethods();
            for (int i = 0; i < methods.Length; i++)
                if (methods[i] == method)
                    return impl.GetMethodParameters(i);

            Debug.Fail("Unreachable code");
            return null;
        }

#if !IMPORTER

        internal override string[] GetEnclosingMethod()
        {
            return impl.GetEnclosingMethod();
        }

        /// <summary>
        /// Gets the name of the source file that declared this type.
        /// </summary>
        /// <returns></returns>
        internal override string GetSourceFileName()
        {
            return sourceFileName;
        }

        /// <summary>
        /// Gets the metadata token of the specified method.
        /// </summary>
        /// <param name="mb"></param>
        /// <returns></returns>
        int GetMethodBaseToken(MethodBase mb)
        {
            if (mb is MethodBuilder mbld)
            {
#if NETFRAMEWORK
                return mbld.GetToken().Token;
#else
                try
                {
                    return mbld.GetMetadataToken();
                }
                catch (InvalidOperationException)
                {
                    if (MetadataTokenInternalPropertyInfo != null)
                        return (int)MetadataTokenInternalPropertyInfo.GetValue(mbld);
                }
#endif
            }

            try
            {
#if NETFRAMEWORK
                return mb.MetadataToken;
#else
                return mb.GetMetadataToken();
#endif
            }
            catch (InvalidOperationException)
            {
                // Dynamic methods (and other token-less members) have no metadata token. IKVM uses
                // owned DynamicMethods for reflection/MethodHandle accessors (e.g. FastMethodAccessor
                // for Method.invoke); on Mono these surface as RuntimeMethodInfo frames with a non-null
                // DeclaringType but a nil token, so this path is reached while formatting stack traces.
                // Return 0 so GetSourceLineNumber simply finds no matching method and reports no line.
                return 0;
            }
        }

        /// <summary>
        /// Gets the line number within the original source of the specified method that maps to the specified offset in the IL.
        /// </summary>
        /// <param name="mb"></param>
        /// <param name="ilOffset"></param>
        /// <returns></returns>
        internal override int GetSourceLineNumber(MethodBase mb, int ilOffset)
        {
            if (lineNumberTables != null)
            {
                var token = GetMethodBaseToken(mb);
                var methods = GetMethods();
                for (int i = 0; i < methods.Length; i++)
                {
                    if (GetMethodBaseToken(methods[i].GetMethod()) == token)
                    {
                        // read once: an in-place relink swaps the entry (ExchangeLineNumberTable)
                        var table = lineNumberTables[i];
                        if (table != null)
                            return new LineNumberTableAttribute(table).GetLineNumber(ilOffset);

                        break;
                    }
                }
            }

            return -1;
        }

        /// <summary>
        /// wasm fork: replaces method <paramref name="index"/>'s line number table for an in-place relink
        /// (ByteCodeHelper.FlushRelinkBatch), whose generation-2 IL offsets differ from generation 1's. Returns the previous
        /// table. A frame still running generation 1 after the swap reports no IL offset (the runtime knows its body is
        /// superseded), so the one table always matches the offsets a frame reports.
        /// </summary>
        internal byte[] ExchangeLineNumberTable(int index, byte[] table)
        {
            var tables = lineNumberTables;
            if (tables == null)
            {
                if (table == null)
                    return null;

                System.Threading.Interlocked.CompareExchange(ref lineNumberTables, new byte[GetMethods().Length][], null);
                tables = lineNumberTables;
            }

            if ((uint)index >= (uint)tables.Length)
                return null;

            return System.Threading.Interlocked.Exchange(ref tables[index], table);
        }

        object[] DecodeAnnotations(object[] definitions)
        {
            if (definitions == null)
                return null;

            var loader = ClassLoader.GetJavaClassLoader();
            var annotations = new List<object>();

            for (int i = 0; i < definitions.Length; i++)
            {
                var obj = JVM.NewAnnotation(loader, definitions[i]);
                if (obj != null)
                    annotations.Add(obj);
            }

            return annotations.ToArray();
        }

        internal override object[] GetDeclaredAnnotations()
        {
            return DecodeAnnotations(impl.GetDeclaredAnnotations());
        }

        /// <summary>
        /// wasm fork: the class's annotation definitions undecoded (JVM.RawRetentionIsRuntime), or null before the type
        /// is finished -- only FinishedTypeImpl holds them.
        /// </summary>
        internal object[] GetRawDeclaredAnnotations()
        {
            var i = impl;
            return i is FinishedTypeImpl ? i.GetDeclaredAnnotations() : null;
        }

        internal override object[] GetMethodAnnotations(RuntimeJavaMethod mw)
        {
            RuntimeJavaMethod[] methods = GetMethods();
            for (int i = 0; i < methods.Length; i++)
            {
                if (methods[i] == mw)
                {
                    return DecodeAnnotations(impl.GetMethodAnnotations(i));
                }
            }
            Debug.Fail("Unreachable code");
            return null;
        }

        internal override object[][] GetParameterAnnotations(RuntimeJavaMethod mw)
        {
            RuntimeJavaMethod[] methods = GetMethods();
            for (int i = 0; i < methods.Length; i++)
            {
                if (methods[i] == mw)
                {
                    object[][] annotations = impl.GetParameterAnnotations(i);
                    if (annotations != null)
                    {
                        object[][] objs = new object[annotations.Length][];
                        for (int j = 0; j < annotations.Length; j++)
                        {
                            objs[j] = DecodeAnnotations(annotations[j]);
                        }
                        return objs;
                    }
                    return null;
                }
            }
            Debug.Fail("Unreachable code");
            return null;
        }

        internal override object[] GetFieldAnnotations(RuntimeJavaField fw)
        {
            RuntimeJavaField[] fields = GetFields();
            for (int i = 0; i < fields.Length; i++)
            {
                if (fields[i] == fw)
                {
                    return DecodeAnnotations(impl.GetFieldAnnotations(i));
                }
            }
            Debug.Fail("Unreachable code");
            return null;
        }

        internal override object GetAnnotationDefault(RuntimeJavaMethod mw)
        {
            RuntimeJavaMethod[] methods = GetMethods();
            for (int i = 0; i < methods.Length; i++)
            {
                if (methods[i] == mw)
                {
                    object defVal = impl.GetMethodDefaultValue(i);
                    if (defVal != null)
                    {
                        return JVM.NewAnnotationElementValue(mw.DeclaringType.ClassLoader.GetJavaClassLoader(), mw.ReturnType.EnsureLoadable(mw.DeclaringType.ClassLoader).ClassObject, defVal);
                    }
                    return null;
                }
            }
            Debug.Fail("Unreachable code");
            return null;
        }

        private Type GetBaseTypeForDefineType()
        {
            return BaseTypeWrapper.TypeAsBaseType;
        }

#endif

#if IMPORTER

        internal object GetRawMethodDefaultValue(RuntimeJavaMethod method)
        {
            var methods = GetMethods();
            for (int i = 0; i < methods.Length; i++)
                if (methods[i] == method)
                    return impl.GetMethodDefaultValue(i);

            return null;
        }

        protected virtual Type GetBaseTypeForDefineType()
        {
            return BaseTypeWrapper.TypeAsBaseType;
        }

        internal virtual RuntimeJavaMethod[] GetReplacedMethodsFor(RuntimeJavaMethod mw)
        {
            return null;
        }

#endif // IMPORTER

        internal override MethodBase GetSerializationConstructor()
        {
            return automagicSerializationCtor;
        }

        private Type[] GetModOpt(RuntimeJavaType tw, bool mustBePublic)
        {
            return GetModOpt(ClassLoader.GetTypeWrapperFactory(), tw, mustBePublic);
        }

        internal static Type[] GetModOpt(RuntimeJavaTypeFactory context, RuntimeJavaType tw, bool mustBePublic)
        {
            Type[] modopt = Type.EmptyTypes;
            if (tw.IsUnloadable)
            {
                if (((RuntimeUnloadableJavaType)tw).MissingType == null)
                {
                    modopt = new Type[] { ((RuntimeUnloadableJavaType)tw).GetCustomModifier(context) };
                }
            }
            else
            {
                RuntimeJavaType tw1 = tw.IsArray ? tw.GetUltimateElementTypeWrapper() : tw;
                if (tw1.IsErasedOrBoxedPrimitiveOrRemapped || tw.IsGhostArray || (mustBePublic && !tw1.IsPublic))
                {
                    // FXBUG Ref.Emit refuses arrays in custom modifiers, so we add an array type for each dimension
                    modopt = new Type[tw.ArrayRank + 1];
                    modopt[0] = GetModOptHelper(tw1);
                    for (int i = 1; i < modopt.Length; i++)
                    {
                        modopt[i] = tw.Context.Types.Array;
                    }
                }
            }
            return modopt;
        }

        private static Type GetModOptHelper(RuntimeJavaType tw)
        {
            Debug.Assert(!tw.IsUnloadable);
            if (tw.IsArray)
            {
                return RuntimeArrayJavaType.MakeArrayType(GetModOptHelper(tw.GetUltimateElementTypeWrapper()), tw.ArrayRank);
            }
            else if (tw.IsGhost)
            {
                return tw.TypeAsTBD;
            }
            else
            {
                return tw.TypeAsBaseType;
            }
        }

#if IMPORTER
        private bool NeedsType2AccessStub(RuntimeJavaField fw)
        {
            Debug.Assert(this.IsPublic && fw.DeclaringType == this);
            return fw.IsType2FinalField
                || (fw.HasNonPublicTypeInSignature
                    && (fw.IsPublic || (fw.IsProtected && !this.IsFinal))
                    && (fw.FieldTypeWrapper.IsUnloadable || fw.FieldTypeWrapper.IsAccessibleFrom(this) || fw.FieldTypeWrapper.InternalsVisibleTo(this)));
        }
#endif

        internal static bool RequiresDynamicReflectionCallerClass(string classFile, string method, string signature)
        {
            return (classFile == "java.lang.ClassLoader" && method == "getParent" && signature == "()Ljava.lang.ClassLoader;")
                || (classFile == "java.lang.Thread" && method == "getContextClassLoader" && signature == "()Ljava.lang.ClassLoader;")
                || (classFile == "java.io.ObjectStreamField" && method == "getType" && signature == "()Ljava.lang.Class;")
                || (classFile == "javax.sql.rowset.serial.SerialJavaObject" && method == "getFields" && signature == "()[Ljava.lang.reflect.Field;")
                // JDK 9+: caller-sensitive methods that can be overridden or implement an interface method
                || (classFile is "java.lang.reflect.AccessibleObject" && method is "setAccessible" or "trySetAccessible" or "canAccess")
                || (classFile is "java.lang.reflect.Field" or "java.lang.reflect.Method" or "java.lang.reflect.Constructor" && method == "setAccessible")
                || (classFile == "java.lang.foreign.MemorySegment" && method == "reinterpret")
                || (classFile == "java.lang.foreign.AddressLayout" && method == "withTargetLayout")
                || (classFile == "java.lang.foreign.Linker" && method is "downcallHandle" or "upcallStub")
                || (classFile.StartsWith("jdk.internal.foreign.", StringComparison.Ordinal) && method is "reinterpret" or "withTargetLayout" or "downcallHandle" or "upcallStub")
                ;
        }


        internal override object[] GetConstantPool()
        {
            Finish();
            return impl.GetConstantPool();
        }

        internal override byte[] GetRawTypeAnnotations()
        {
            Finish();
            return impl.GetRawTypeAnnotations();
        }

        internal override byte[] GetMethodRawTypeAnnotations(RuntimeJavaMethod mw)
        {
            Finish();
            return impl.GetMethodRawTypeAnnotations(Array.IndexOf(GetMethods(), mw));
        }

        internal override byte[] GetFieldRawTypeAnnotations(RuntimeJavaField fw)
        {
            Finish();
            return impl.GetFieldRawTypeAnnotations(Array.IndexOf(GetFields(), fw));
        }

#if !IMPORTER && !EXPORTER
        internal override RuntimeJavaType Host
        {
            get { return impl.Host; }
        }
#endif

        [Conditional("IMPORTER")]
        internal void EmitLevel4Warning(HardError error, string message)
        {
#if IMPORTER
            if (ClassLoader.WarningLevelHigh)
            {
                switch (error)
                {
                    case HardError.AbstractMethodError:
                        ClassLoader.Diagnostics.EmittedAbstractMethodError(this.Name, message);
                        break;
                    case HardError.IncompatibleClassChangeError:
                        ClassLoader.Diagnostics.EmittedIncompatibleClassChangeError(this.Name, message);
                        break;
                    default:
                        throw new InvalidOperationException();
                }
            }
#endif
        }
    }

}
