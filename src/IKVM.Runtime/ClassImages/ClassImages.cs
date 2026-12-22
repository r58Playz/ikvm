#if !IMPORTER && !EXPORTER && !FIRST_PASS

namespace IKVM.Runtime
{

    /// <summary>
    /// For class loaders that take classes from images (ikvm.lang.ClassImagePolicy).
    /// </summary>
    public static class ClassImages
    {

        /// <summary>
        /// Whether the loader can define a class as an image's without its bytes. Defining a class compares its bytes with those the
        /// image's was compiled from, for which a loader has to read them and do all that it does to them. One that knows by
        /// other means that they would be the same passes defineClass an empty array instead. That is no class file: where this
        /// returns false, it is a ClassFormatError.
        /// </summary>
        /// <param name="loader">The loader that is to define the class, a ClassImagePolicy.</param>
        /// <param name="image">The image, as imageFor would name it.</param>
        /// <param name="className">The binary name of the class.</param>
        public static bool CanDefine(global::java.lang.ClassLoader loader, string image, string className)
        {
            return JVM.Context.ClassLoaderFactory.GetClassLoaderWrapper(loader).CanDefineFromImage(image, className);
        }

        /// <summary>
        /// Whether the image has a class of that name at all, if perhaps one the loader cannot use: it was compiled from other
        /// bytes, or refers to a class that was (ClassImagePolicy.changedClasses).
        /// </summary>
        /// <param name="loader">The loader, a ClassImagePolicy.</param>
        /// <param name="image">The image, as imageFor would name it.</param>
        /// <param name="className">The binary name of the class.</param>
        public static bool Contains(global::java.lang.ClassLoader loader, string image, string className)
        {
            return JVM.Context.ClassLoaderFactory.GetClassLoaderWrapper(loader).IsInImage(image, className);
        }

    }

}

#endif
