/*
  Copyright (C) 2002-2014 Jeroen Frijters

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
using System.Diagnostics;

using IKVM.Attributes;

using System.Linq;
using IKVM.CoreLib.Diagnostics;
using System.Threading;



#if IMPORTER || EXPORTER
using IKVM.Reflection;
using IKVM.Reflection.Emit;

using Type = IKVM.Reflection.Type;
#else
using System.Reflection;
using System.Reflection.Emit;
#endif

namespace IKVM.Runtime
{

    abstract class RuntimeJavaMethod : RuntimeJavaMember
    {

        MethodBase method;
        string[] declaredExceptions;
        RuntimeJavaType returnTypeWrapper;
        RuntimeJavaType[] parameterTypeWrappers;

#if !IMPORTER && !FIRST_PASS && !EXPORTER
        volatile java.lang.reflect.Executable reflectionMethod;
#endif

#if EMITTERS

        internal virtual void EmitCall(CodeEmitter ilgen)
        {
            throw new InvalidOperationException();
        }

        internal virtual void EmitCallvirt(CodeEmitter ilgen)
        {
            throw new InvalidOperationException();
        }

        internal virtual void EmitCallvirtReflect(CodeEmitter ilgen)
        {
            EmitCallvirt(ilgen);
        }

        internal virtual void EmitNewobj(CodeEmitter ilgen)
        {
            throw new InvalidOperationException();
        }

        internal virtual bool EmitIntrinsic(EmitIntrinsicContext context)
        {
            return Intrinsics.Emit(context);
        }

#endif // EMITTERS

        internal virtual bool IsDynamicOnly => false;

        /// <summary>
        /// Initializes a new instance.
        /// </summary>
        /// <param name="declaringType"></param>
        /// <param name="name"></param>
        /// <param name="sig"></param>
        /// <param name="method"></param>
        /// <param name="returnType"></param>
        /// <param name="parameterTypes"></param>
        /// <param name="modifiers"></param>
        /// <param name="flags"></param>
        internal RuntimeJavaMethod(RuntimeJavaType declaringType, string name, string sig, MethodBase method, RuntimeJavaType returnType, RuntimeJavaType[] parameterTypes, Modifiers modifiers, MemberFlags flags) :
            base(declaringType, name, sig, modifiers, flags)
        {
            Profiler.Count("MethodWrapper");

            this.method = method;
            Debug.Assert(((returnType == null) == (parameterTypes == null)) || (returnType == declaringType.Context.PrimitiveJavaTypeFactory.VOID));
            this.returnTypeWrapper = returnType;
            this.parameterTypeWrappers = parameterTypes;
            if (Intrinsics.IsIntrinsic(this))
                SetIntrinsicFlag();

            UpdateNonPublicTypeInSignatureFlag();
        }

        void UpdateNonPublicTypeInSignatureFlag()
        {
            if ((IsPublic || IsProtected) && (returnTypeWrapper != null && parameterTypeWrappers != null) && !(this is RuntimeAccessStubJavaMethod) && !(this is RuntimeConstructorAccessStubJavaMethod))
            {
                if (!returnTypeWrapper.IsPublic && !returnTypeWrapper.IsUnloadable)
                {
                    SetNonPublicTypeInSignatureFlag();
                }
                else
                {
                    foreach (RuntimeJavaType tw in parameterTypeWrappers)
                    {
                        if (!tw.IsPublic && !tw.IsUnloadable)
                        {
                            SetNonPublicTypeInSignatureFlag();
                            break;
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Sets the declared exceptions for the method.
        /// </summary>
        /// <param name="exceptions"></param>
        internal void SetDeclaredExceptions(string[] exceptions)
        {
            declaredExceptions = exceptions != null && exceptions.Length > 0 ? (string[])exceptions.Clone() : Array.Empty<string>();
        }

        /// <summary>
        /// Gest the declared exceptions for the method.
        /// </summary>
        /// <returns></returns>
        internal string[] GetDeclaredExceptions()
        {
            return declaredExceptions;
        }

#if !IMPORTER && !EXPORTER

        internal java.lang.reflect.Executable ToMethodOrConstructor(bool copy)
        {
#if FIRST_PASS
            throw new NotImplementedException();
#else
            var method = reflectionMethod;
            if (method == null)
            {
                Link();

                var loader = DeclaringType.ClassLoader;
                var argTypes = GetParameters();
                var parameterTypes = new java.lang.Class[argTypes.Length];
                for (int i = 0; i < argTypes.Length; i++)
                    parameterTypes[i] = argTypes[i].EnsureLoadable(loader).ClassObject;

                var checkedExceptions = GetExceptions();
                if (IsConstructor)
                {
                    method = new java.lang.reflect.Constructor(
                        DeclaringType.ClassObject,
                        parameterTypes,
                        checkedExceptions,
                        (int)Modifiers | (IsInternal ? 0x40000000 : 0),
                        Array.IndexOf(DeclaringType.GetMethods(), this),
                        DeclaringType.GetGenericMethodSignature(this),
                        null,
                        null
                    );
                }
                else
                {
                    method = new java.lang.reflect.Method(
                        DeclaringType.ClassObject,
                        Name,
                        parameterTypes,
                        ReturnType.EnsureLoadable(loader).ClassObject,
                        checkedExceptions,
                        (int)Modifiers | (IsInternal ? 0x40000000 : 0),
                        Array.IndexOf(DeclaringType.GetMethods(), this),
                        DeclaringType.GetGenericMethodSignature(this),
                        null,
                        null,
                        null
                    );
                }

                Interlocked.CompareExchange(ref reflectionMethod, method, null);
                method = reflectionMethod;
            }

            if (copy)
            {
                if (method is java.lang.reflect.Constructor ctor)
                    return ctor.copy();
                else
                    return ((java.lang.reflect.Method)method).copy();
            }

            return method;
#endif
        }


#if !FIRST_PASS

        java.lang.Class[] GetExceptions()
        {
            var classes = declaredExceptions;
            var types = Type.EmptyTypes;
            if (classes == null)
            {
                // NOTE if method is a MethodBuilder, GetCustomAttributes doesn't work (and if
                // the method had any declared exceptions, the declaredExceptions field would have
                // been set)
                if (method != null && method is not MethodBuilder)
                {
                    var attr = DeclaringType.Context.AttributeHelper.GetThrows(method);
                    if (attr != null)
                    {
                        classes = attr.classes;
                        types = attr.types;
                    }
                }
            }

            if (classes != null)
            {
                var array = new java.lang.Class[classes.Length];
                for (int i = 0; i < classes.Length; i++)
                    array[i] = DeclaringType.ClassLoader.LoadClassByName(classes[i]).ClassObject;

                return array;
            }
            else
            {
                var array = new java.lang.Class[types.Length];
                for (int i = 0; i < types.Length; i++)
                    array[i] = types[i];

                return array;
            }
        }

#endif // !FIRST_PASS

        internal static RuntimeJavaMethod FromExecutable(java.lang.reflect.Executable executable)
        {
#if FIRST_PASS
            throw new NotImplementedException();
#else
            return RuntimeJavaType.FromClass(executable.getDeclaringClass()).GetMethods()[executable._slot()];
#endif
        }

#endif // !IMPORTER && !EXPORTER

        /// <summary>
        /// Finds the <see cref="RuntimeJavaMethod"/> represented by the specified cookie.
        /// </summary>
        /// <param name="cookie"></param>
        /// <returns></returns>
        [System.Security.SecurityCritical]
        internal static RuntimeJavaMethod FromCookie(IntPtr cookie)
        {
            return (RuntimeJavaMethod)FromCookieImpl(cookie);
        }

        internal bool IsLinked
        {
            get
            {
                return parameterTypeWrappers != null;
            }
        }

        internal void Link()
        {
            Link(LoadMode.Link);
        }

        internal void Link(LoadMode mode)
        {
            lock (this)
                if (parameterTypeWrappers != null)
                    return;

            var loader = this.DeclaringType.ClassLoader;
            var ret = loader.RetTypeWrapperFromSig(Signature, mode);
            var parameters = loader.ArgJavaTypeListFromSig(Signature, mode);

            lock (this)
            {
                    // critical code in the finally block to avoid Thread.Abort interrupting the thread
					// removed for mono aot
                    if (parameterTypeWrappers == null)
                    {
                        Debug.Assert(returnTypeWrapper == null || returnTypeWrapper == DeclaringType.Context.PrimitiveJavaTypeFactory.VOID);

                        returnTypeWrapper = ret;
                        parameterTypeWrappers = parameters;
                        UpdateNonPublicTypeInSignatureFlag();
                        if (method == null)
                        {
                            try
                            {
                                DoLinkMethod();
                            }
                            catch
                            {
                                // HACK if linking fails, we unlink to make sure
                                // that the next link attempt will fail again
                                returnTypeWrapper = null;
                                parameterTypeWrappers = null;
                                throw;
                            }
                        }
                    }
            }
        }

        protected virtual void DoLinkMethod()
        {
            method = DeclaringType.LinkMethod(this);
        }

        [Conditional("DEBUG")]
        internal void AssertLinked()
        {
            if (!(parameterTypeWrappers != null && returnTypeWrapper != null))
                DeclaringType.ClassLoader.Diagnostics.GenericRuntimeError($"AssertLinked failed: {DeclaringType.Name}::{Name}{Signature}");

            Debug.Assert(parameterTypeWrappers != null && returnTypeWrapper != null, DeclaringType.Name + "::" + Name + Signature);
        }

        internal RuntimeJavaType ReturnType
        {
            get
            {
                AssertLinked();
                return returnTypeWrapper;
            }
        }

        /// <summary>
        /// Gives the unloadable types of this method's signature the custom modifiers they have in the method it overrides. Only
        /// before the method is defined.
        /// </summary>
        /// <param name="baseMethod"></param>
        internal void AdoptUnloadableModifiers(RuntimeJavaMethod baseMethod)
        {
            AssertLinked();

            if (returnTypeWrapper is RuntimeUnloadableJavaType ret && baseMethod.ReturnType is RuntimeUnloadableJavaType baseRet)
                returnTypeWrapper = ret.WithCustomModifier(baseRet.CustomModifier);

            var baseParameters = baseMethod.GetParameters();
            RuntimeJavaType[] parameters = null;
            for (int i = 0; i < parameterTypeWrappers.Length; i++)
                if (parameterTypeWrappers[i] is RuntimeUnloadableJavaType par && baseParameters[i] is RuntimeUnloadableJavaType basePar && par.WithCustomModifier(basePar.CustomModifier) is var own && own != par)
                    (parameters ??= (RuntimeJavaType[])parameterTypeWrappers.Clone())[i] = own;

            if (parameters != null)
                parameterTypeWrappers = parameters;
        }

        internal RuntimeJavaType[] GetParameters()
        {
            AssertLinked();
            return parameterTypeWrappers;
        }

#if !EXPORTER
        internal DefineMethodHelper GetDefineMethodHelper()
        {
            return new DefineMethodHelper(this);
        }
#endif

        internal Type ReturnTypeForDefineMethod
        {
            get
            {
                return ReturnType.TypeAsSignatureType;
            }
        }

        internal Type[] GetParametersForDefineMethod()
        {
            RuntimeJavaType[] wrappers = GetParameters();
            int len = wrappers.Length;
            if (HasCallerID)
            {
                len++;
            }
            Type[] temp = new Type[len];
            for (int i = 0; i < wrappers.Length; i++)
            {
                temp[i] = wrappers[i].TypeAsSignatureType;
            }
            if (HasCallerID)
            {
                temp[len - 1] = DeclaringType.Context.JavaBase.TypeOfIkvmInternalCallerID.TypeAsSignatureType;
            }
            return temp;
        }

        // we expose the underlying MethodBase object,
        // for Java types, this is the method that contains the compiled Java bytecode
        // for remapped types, this is the mbCore method (not the helper)
        // Note that for some artificial methods (notably wrap() in enums), method is null
        internal MethodBase GetMethod()
        {
            AssertLinked();
            return method;
        }

        internal string RealName
        {
            get
            {
                AssertLinked();
                return method.Name;
            }
        }

        internal bool IsAbstract
        {
            get
            {
                return (Modifiers & Modifiers.Abstract) != 0;
            }
        }

        internal bool RequiresNonVirtualDispatcher
        {
            get
            {
                return !IsConstructor
                    && !IsStatic
                    && !IsPrivate
                    && !IsAbstract
                    && !IsFinal
                    && !DeclaringType.IsFinal;
            }
        }

#if !IMPORTER && !EXPORTER

        internal Type GetDelegateType()
        {
            var paramTypes = GetParameters();
            if (paramTypes.Length > MethodHandleUtil.MaxArity)
            {
                var type = DeclaringType.TypeAsBaseType.Assembly.GetType(ReturnType == DeclaringType.Context.PrimitiveJavaTypeFactory.VOID ? "__<>NVIV`" + paramTypes.Length : "__<>NVI`" + (paramTypes.Length + 1));
                if (type == null)
                    type = DeclaringType.ClassLoader.GetTypeWrapperFactory().DefineDelegate(paramTypes.Length, ReturnType == DeclaringType.Context.PrimitiveJavaTypeFactory.VOID);

                var types = new Type[paramTypes.Length + (ReturnType == DeclaringType.Context.PrimitiveJavaTypeFactory.VOID ? 0 : 1)];
                for (int i = 0; i < paramTypes.Length; i++)
                    types[i] = paramTypes[i].TypeAsSignatureType;

                if (ReturnType != DeclaringType.Context.PrimitiveJavaTypeFactory.VOID)
                    types[types.Length - 1] = ReturnType.TypeAsSignatureType;

                return type.MakeGenericType(types);
            }

            return DeclaringType.Context.MethodHandleUtil.CreateMemberWrapperDelegateType(paramTypes, ReturnType);
        }

        /// <summary>
        /// Resolves the potentially dynamic member into it's final runtime method.
        /// </summary>
        internal void ResolveMethod()
        {
#if FIRST_PASS
            throw new NotImplementedException();
#else
            // if we've still got the builder object, we need to replace it with the real thing before we can call it
            var mb = method as MethodBuilder;
            if (mb != null)
            {
#if NETFRAMEWORK
                method = mb.Module.ResolveMethod(mb.GetToken().Token);
#else
                // though ResolveMethod exists, Core 3.1 does not provide a stable way to obtain the resulting metadata token
                // instead we have to scan the methods for the one that matches the signature using the runtime type instances
                // FIXME .NET 6

                var parameters = GetParameters();

                // Java instance methods compiled as static CLR methods (private interface
                // instance methods) carry an explicit this parameter typed as the declaring type
                var thisParam = mb.IsStatic && !IsStatic ? 1 : 0;

                var typeLength = parameters.Length + thisParam;
                if (HasCallerID)
                    typeLength++;

                var types = new Type[typeLength];
                if (thisParam != 0)
                    types[0] = DeclaringType.TypeAsTBD;
                for (int i = 0; i < parameters.Length; i++)
                {
                    // unloadable signature types are erased to object and cannot be finished
                    if (!parameters[i].IsUnloadable)
                        parameters[i].Finish();
                    types[i + thisParam] = parameters[i].TypeAsSignatureType;
                }

                if (HasCallerID)
                    types[typeLength - 1] = DeclaringType.Context.JavaBase.TypeOfIkvmInternalCallerID.TypeAsSignatureType;

                if (ReturnType != null && !ReturnType.IsUnloadable)
                    ReturnType.Finish();

                var flags = BindingFlags.DeclaredOnly;
                flags |= mb.IsPublic ? BindingFlags.Public : BindingFlags.NonPublic;
                flags |= mb.IsStatic ? BindingFlags.Static : BindingFlags.Instance;

                // Java overloads may erase to identical CIL parameter types (e.g. unloadable
                // signature types become object); IKVM disambiguates such signatures with optional
                // custom modifiers, so when the plain type match is ambiguous the modifiers decide
                var candidates = new System.Collections.Generic.List<MethodBase>();
                foreach (var i in DeclaringType.TypeAsTBD.GetMethods(flags))
                    if (i.Name == mb.Name && i.GetParameters().Select(j => j.ParameterType).SequenceEqual(types) && i.ReturnType.Equals(ReturnType.TypeAsSignatureType))
                        candidates.Add(i);
                if (candidates.Count == 0)
                    foreach (var i in DeclaringType.TypeAsTBD.GetConstructors(flags))
                        if (i.GetParameters().Select(j => j.ParameterType).SequenceEqual(types))
                            candidates.Add(i);

                if (candidates.Count == 1)
                    method = candidates[0];
                else if (candidates.Count > 1)
                    method = candidates.FirstOrDefault(MatchesModOpt) ?? candidates[0];
                else
                    throw new InternalException($"Could not resolve method against runtime type: {DeclaringType.Name}.{Name}{Signature}");

                if (method == null)
                    throw new InternalException("Could not resolve method against runtime type.");
#endif
            }
#endif
        }

#if !FIRST_PASS && !NETFRAMEWORK

        /// <summary>
        /// Returns true if the candidate's parameter and return optional custom modifiers match the ones
        /// IKVM would emit for this method's signature (used to disambiguate erased overloads).
        /// </summary>
        /// <remarks>
        /// The return modifier is the ONLY difference between a covariant override and its javac bridge when
        /// the covariant return type is unloadable: both returns erase to object and the parameters are
        /// identical, so a parameter-only test resolved both to whichever GetMethods listed first. The relink
        /// then installed the bridge's generation-2 body (`return this.m(x)`) on the real method, which became
        /// unconditional self-recursion (glsl-transformer's ASTBuilder.visitLiteralExpression under Iris).
        /// </remarks>
        bool MatchesModOpt(MethodBase candidate)
        {
            var parameters = GetParameters();
            var pi = candidate.GetParameters();
            var factory = DeclaringType.ClassLoader.GetTypeWrapperFactory();

            // skip the explicit this parameter of Java instance methods compiled as static CLR methods
            var thisParam = candidate.IsStatic && !IsStatic ? 1 : 0;

            for (int i = 0; i < parameters.Length; i++)
                if (!MatchesModOpt(RuntimeByteCodeJavaType.GetModOpt(factory, parameters[i], false), pi[i + thisParam].GetOptionalCustomModifiers()))
                    return false;

            if (candidate is MethodInfo mi && ReturnType != null)
                if (!MatchesModOpt(RuntimeByteCodeJavaType.GetModOpt(factory, ReturnType, false), mi.ReturnParameter.GetOptionalCustomModifiers()))
                    return false;

            return true;
        }

        static bool MatchesModOpt(Type[] expected, Type[] actual)
        {
            if (expected.Length != actual.Length)
                return false;

            for (int j = 0; j < expected.Length; j++)
                if (ContainsType(actual, expected[j]) == false)
                    return false;

            return true;
        }

        /// <summary>
        /// Membership test for a type in a set of custom modifiers reflection handed back, tolerating the
        /// builder/runtime split.
        /// </summary>
        /// <remarks>
        /// Type equality across that split is asymmetric: a TypeBuilder equals the runtime type it was created
        /// into, but the runtime type does not equal the builder. Array.IndexOf and friends compare the wrong
        /// way round (element.Equals(value)), so a builder-side expectation silently matches nothing -- and a
        /// no-match here does not fail loudly, it falls through to picking the first candidate, i.e. the wrong
        /// overload. Try both directions.
        /// </remarks>
        static bool ContainsType(Type[] haystack, Type needle)
        {
            foreach (var i in haystack)
                if (ReferenceEquals(i, needle) || needle.Equals(i) || i.Equals(needle))
                    return true;

            return false;
        }

#endif

        [HideFromJava]
        internal virtual object InvokeNonvirtualRemapped(object obj, object[] args)
        {
            throw new InvalidOperationException();
        }

        /// <summary>
        /// Dynamically invokes the method and potentially unwraps any exceptions.
        /// </summary>
        /// <param name="mb"></param>
        /// <param name="obj"></param>
        /// <param name="args"></param>
        /// <returns></returns>
        [HideFromJava]
        protected static object InvokeAndUnwrapException(MethodBase mb, object obj, object[] args)
        {
#if FIRST_PASS
            throw new NotImplementedException();
#else
            try
            {
                return mb.Invoke(obj, args);
            }
            catch (TargetInvocationException e)
            {
                throw ikvm.runtime.Util.mapException(e.InnerException);
            }
#endif
        }

        /// <summary>
        /// Dynamically invokes the method and potentially unwraps any exceptions.
        /// </summary>
        /// <param name="obj"></param>
        /// <param name="args"></param>
        /// <returns></returns>
        [HideFromJava]
        internal virtual object Invoke(object obj, object[] args)
        {
            return InvokeAndUnwrapException(method, obj, args);
        }

        [HideFromJava]
        internal virtual object CreateInstance(object[] args)
        {
#if FIRST_PASS
            throw new NotImplementedException();
#else
            try
            {
                return ((ConstructorInfo)method).Invoke(args);
            }
            catch (TargetInvocationException x)
            {
                throw ikvm.runtime.Util.mapException(x.InnerException);
            }
#endif
        }

#endif // !IMPORTER && !EXPORTER

        internal static OpCode SimpleOpCodeToOpCode(SimpleOpCode opc) => opc switch
        {
            SimpleOpCode.Call => OpCodes.Call,
            SimpleOpCode.Callvirt => OpCodes.Callvirt,
            SimpleOpCode.Newobj => OpCodes.Newobj,
            _ => throw new InvalidOperationException(),
        };

        internal virtual bool IsOptionalAttributeAnnotationValue => false;

        internal bool IsConstructor => Name == (object)StringConstants.INIT;

        internal bool IsClassInitializer => Name == (object)StringConstants.CLINIT;

        internal bool IsVirtual => (modifiers & (Modifiers.Static | Modifiers.Private)) == 0 && !IsConstructor;

        internal bool IsFinalizeOrClone
        {
            get
            {
                return IsProtected && (DeclaringType == DeclaringType.Context.JavaBase.TypeOfJavaLangObject || DeclaringType == DeclaringType.Context.JavaBase.TypeOfjavaLangThrowable) && (Name == StringConstants.CLONE || Name == StringConstants.FINALIZE);
            }
        }
    }

}
