package dalvik.system;

import java.io.File;
import java.net.URL;
import java.net.URLClassLoader;

public class BaseDexClassLoader extends URLClassLoader {
    public BaseDexClassLoader(String dexPath, File optimizedDirectory, String librarySearchPath, ClassLoader parent) {
        super(new URL[0], parent);
    }

    public String findLibrary(String name) {
        return null;
    }
}
