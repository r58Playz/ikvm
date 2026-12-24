using System;

namespace IKVM.Attributes
{

    /// <summary>
    /// wasm fork: the classes HotSpot's verifier loads as it links this one (IKVM.Runtime.VerifierLoads), in pairs of an expected type
    /// and an actual one that is loaded too if the expected one is a class. A number is a type's token in this module, a negative
    /// one -1 - n for the n-th name, and 0 stands for none. On an assembly, without numbers: its classes ask their loader for
    /// themselves before they are initialized (ikvmc -classimageloads).
    /// </summary>
    [AttributeUsage(AttributeTargets.Assembly | AttributeTargets.Class | AttributeTargets.Interface)]
    public sealed class VerifierLoadsAttribute : Attribute
    {

        readonly int[] types;
        readonly string[] names;

        /// <summary>
        /// Initializes a new instance.
        /// </summary>
        public VerifierLoadsAttribute(int[] types, string[] names)
        {
            this.types = types;
            this.names = names;
        }

        public int[] Types => types;

        public string[] Names => names;

    }

}
