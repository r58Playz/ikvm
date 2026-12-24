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

#if IMPORTER || EXPORTER
using IKVM.Reflection;
using IKVM.Reflection.Emit;

using Type = IKVM.Reflection.Type;
#else
#endif

#if IMPORTER
using IKVM.Tools.Importer;
#endif

namespace IKVM.Runtime
{

    sealed class RuntimeUnloadableJavaType : RuntimeJavaType
    {

        internal const string ContainerTypeName = "__<Unloadable>";

        readonly Type missingType;
        Type customModifier;

        /// <summary>
        /// Initializes a new instance.
        /// </summary>
        /// <param name="context"></param>
        /// <param name="name"></param>
        internal RuntimeUnloadableJavaType(RuntimeContext context, string name) :
            base(context, TypeFlags.None, RuntimeJavaType.UnloadableModifiersHack, name)
        {
#if !EXPORTER
            // under lazy linking unloadable types are the expected mechanism for deferred
            // resolution, not a sign of trouble, so don't spam the console; nor for the runtime's own
            // placeholders (<verifier>), which are made on every start
            if (!JVM.LazyClassLoading && name.StartsWith("<") == false)
                Console.WriteLine($"[IKVM internal] Java type failed to load!! This may crash later {name}");
#endif
        }

        /// <summary>
        /// Initializes a new instace.
        /// </summary>
        /// <param name="context"></param>
        /// <param name="missingType"></param>
        internal RuntimeUnloadableJavaType(RuntimeContext context, Type missingType) :
            this(context, missingType.FullName) // TODO demangle and re-mangle appropriately
        {
            this.missingType = missingType;
        }

        /// <summary>
        /// Initializes a new instance.
        /// </summary>
        /// <param name="context"></param>
        /// <param name="name"></param>
        /// <param name="customModifier"></param>
        internal RuntimeUnloadableJavaType(RuntimeContext context, string name, Type customModifier) :
            this(context, name)
        {
            this.customModifier = customModifier;
        }

        internal override RuntimeJavaType BaseTypeWrapper => null;

        internal override RuntimeClassLoader ClassLoader => null;

        internal override RuntimeJavaType EnsureLoadable(RuntimeClassLoader loader)
        {
            var tw = loader.TryLoadClassByName(this.Name);
            if (tw == null)
                throw new NoClassDefFoundError(this.Name);

            return tw;
        }

        internal override string SigName
        {
            get
            {
                var name = Name;
                if (name.StartsWith("["))
                    return name;

                return "L" + name + ";";
            }
        }

        protected override void LazyPublishMembers()
        {
            throw new InvalidOperationException("LazyPublishMembers called on UnloadableTypeWrapper: " + Name);
        }

        internal override Type TypeAsTBD => throw new InvalidOperationException("get_Type called on UnloadableTypeWrapper: " + Name);

        internal override RuntimeJavaType[] Interfaces
        {
            get
            {
#if IMPORTER
                if (missingType != null)
                {
                    Context.StaticCompiler.IssueMissingTypeMessage(missingType);
                    return Array.Empty<RuntimeJavaType>();
                }
#endif

                throw new InvalidOperationException("get_Interfaces called on UnloadableTypeWrapper: " + Name);
            }
        }

        internal override RuntimeJavaType[] InnerClasses => throw new InvalidOperationException("get_InnerClasses called on UnloadableTypeWrapper: " + Name);

        internal override RuntimeJavaType DeclaringTypeWrapper => throw new InvalidOperationException("get_DeclaringTypeWrapper called on UnloadableTypeWrapper: " + Name);

        internal override void Finish()
        {
            throw new InvalidOperationException("Finish called on UnloadableTypeWrapper: " + Name);
        }

        internal Type MissingType => missingType;

        internal Type CustomModifier => customModifier;

        /// <summary>
        /// Returns a placeholder for the same type that is told apart in signatures by <paramref name="type"/>. The placeholder
        /// itself is every method's of its loader that names the type (<see cref="RuntimeClassLoader"/> makes one for each name),
        /// some of them defined already, so a modifier for one method cannot be set on it.
        /// </summary>
        /// <param name="type"></param>
        /// <returns></returns>
        internal RuntimeUnloadableJavaType WithCustomModifier(Type type)
        {
            return type == null || type == customModifier ? this : new RuntimeUnloadableJavaType(Context, Name, type);
        }

#if EMITTERS

        internal Type GetCustomModifier(RuntimeJavaTypeFactory context)
        {
            // we don't need to lock, because we're only supposed to be called while holding the finish lock
            return customModifier ?? (customModifier = context.DefineUnloadable(this.Name));
        }

        internal override void EmitCheckcast(CodeEmitter ilgen)
        {
            throw new InvalidOperationException("EmitCheckcast called on UnloadableTypeWrapper: " + Name);
        }

        internal override void EmitInstanceOf(CodeEmitter ilgen)
        {
            throw new InvalidOperationException("EmitInstanceOf called on UnloadableTypeWrapper: " + Name);
        }

#endif // EMITTERS

    }

}
