package ikvm.lang;

import java.net.URL;

/**
 * Extension point for class loaders whose classes were compiled ahead of time into class images.
 *
 * A class image is a .NET assembly of compiled classes with a table of the class files they were
 * compiled from. When a loader that implements this interface defines a class, the runtime asks it
 * which image could hold the class; if that image has a class of the same name compiled from the
 * same bytes, the class is the image's and is not translated. Everything before that is the
 * loader's as ever: it finds the bytes, transforms them and calls defineClass, and a class whose
 * bytes differ from the image's is translated as usual.
 *
 * A loader that knows by other means that the bytes would be the same can do without them: it passes
 * defineClass an empty array, once IKVM.Runtime.ClassImages.CanDefine has said that the image has the
 * class.
 *
 * An image belongs to one class loader, whose classes its types are. Compiled classes refer to each
 * other directly, so a loader that changes some of an image's classes must say which
 * (changedClasses): those and the classes that refer to them are translated.
 *
 * Implementations must not load or define classes.
 */
public interface ClassImagePolicy {

    /**
     * Returns the name of the image that may hold the given class, or null to translate it.
     *
     * @param className the class's binary name, e.g. "com.google.common.base.Joiner"
     * @param codeSource where the class is from, usually the URL of its jar, or null if that is not known
     */
    String imageFor(String className, URL codeSource);

    /**
     * Returns the path of the image of the given name, or null if there is none. Called once per name,
     * and also with the name of each assembly an image refers to: an image has the name of its
     * assembly. An image that others were compiled against is this loader's from the first class it
     * defines that is the image's or refers to one.
     */
    String openImage(String image);

    /**
     * Returns the names of the image's classes this loader will define from other bytes than those of
     * the class files, or null if there are none. Called once, when the image or one compiled against
     * it is first asked for. Names of classes the image does not have are ignored.
     */
    default String[] changedClasses(String image) {
        return null;
    }

    /**
     * Returns the loader through which this one finds the classes of the given image, if it delegates
     * to it for every one of them, or null if it defines them itself. The image is that loader's, and
     * another image that was compiled against it is right for this loader too.
     */
    default ClassLoader imageLoader(String image) {
        return null;
    }

    /**
     * Called when a class of an image turns out not to be the one this loader has, and compiled code that refers to it is in
     * use already: the loader defined the class from other bytes and had not said so (changedClasses), or finds another. That
     * code keeps the image's class, so from here on the program can fail, or go on with two versions of one class. The image is
     * wrong for this loader, and the program should be started again without it.
     *
     * Called with locks held, and on threads that may run no Java code: note it and return.
     */
    default void imageConflict(String image, String className) {
    }

}
