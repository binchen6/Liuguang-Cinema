package android.content.res;

import java.io.FileNotFoundException;
import java.io.IOException;
import java.io.InputStream;
import java.net.URL;
import java.net.URLClassLoader;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.TreeSet;
import java.util.zip.ZipFile;

/** Assets are scoped to the source loader captured when this manager is created. */
public class AssetManager {
    public static final int ACCESS_UNKNOWN = 0;
    public static final int ACCESS_RANDOM = 1;
    public static final int ACCESS_STREAMING = 2;
    public static final int ACCESS_BUFFER = 3;
    private final ClassLoader loader;
    public AssetManager() {
        ClassLoader current = Thread.currentThread().getContextClassLoader();
        loader = current == null ? AssetManager.class.getClassLoader() : current;
    }
    public InputStream open(String fileName) throws IOException {
        return open(fileName, ACCESS_STREAMING);
    }
    public InputStream open(String fileName, int mode) throws IOException {
        String name = relative(fileName, false);
        if (mode < ACCESS_UNKNOWN || mode > ACCESS_BUFFER) throw new IllegalArgumentException("Unknown asset access mode");
        URL resource = loader instanceof URLClassLoader urls ? urls.findResource("assets/" + name) : loader.getResource("assets/" + name);
        if (resource == null) throw new FileNotFoundException("Source asset does not exist");
        if (!(resource.getProtocol().equals("file") || resource.getProtocol().equals("jar")))
            throw new IOException("Unsupported source asset location");
        var connection = resource.openConnection();
        if (connection instanceof java.net.JarURLConnection jar && !jar.getJarFileURL().getProtocol().equals("file"))
            throw new IOException("Source assets must be local resources");
        connection.setUseCaches(false);
        return connection.getInputStream();
    }

    public String[] list(String path) throws IOException {
        String name = relative(path, true);
        String prefix = "assets/" + (name.isEmpty() ? "" : name + "/");
        var names = new TreeSet<String>();
        for (URL origin : origins()) {
            if (!origin.getProtocol().equals("file")) continue;
            Path root;
            try { root = Path.of(origin.toURI()); } catch (Exception invalid) { throw new IOException("Invalid source asset origin", invalid); }
            if (Files.isDirectory(root)) {
                Path directory = root.resolve(prefix);
                if (Files.isDirectory(directory)) try (var children = Files.newDirectoryStream(directory)) {
                    for (Path child : children) names.add(child.getFileName().toString());
                }
            } else if (Files.isRegularFile(root)) try (var archive = new ZipFile(root.toFile())) {
                for (var entries = archive.entries(); entries.hasMoreElements();) {
                    String entry = entries.nextElement().getName();
                    if (!entry.startsWith(prefix)) continue;
                    String child = entry.substring(prefix.length()).split("/", 2)[0];
                    if (!child.isEmpty()) names.add(child);
                }
            }
        }
        return names.toArray(String[]::new);
    }
    private URL[] origins() {
        if (loader instanceof URLClassLoader urls) return urls.getURLs();
        var source = AssetManager.class.getProtectionDomain().getCodeSource();
        return source == null ? new URL[0] : new URL[]{source.getLocation()};
    }
    private static String relative(String name, boolean allowRoot) throws IOException {
        if (name == null || name.indexOf('\\') >= 0 || name.indexOf('\0') >= 0 || name.indexOf(':') >= 0 || name.startsWith("/"))
            throw new IOException("Invalid source asset name");
        if (allowRoot && name.isEmpty()) return name;
        for (String part : name.split("/", -1)) if (part.isEmpty() || part.equals(".") || part.equals(".."))
            throw new IOException("Invalid source asset name");
        return name;
    }
}
