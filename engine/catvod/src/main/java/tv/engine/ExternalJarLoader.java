package tv.engine;

import android.content.Context;
import com.github.catvod.spider.Proxy;
import com.googlecode.d2j.dex.Dex2jar;
import okhttp3.OkHttpClient;
import okhttp3.Request;
import okhttp3.Response;

import java.io.ByteArrayOutputStream;
import java.io.File;
import java.io.FileOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.lang.reflect.InvocationTargetException;
import java.lang.reflect.Method;
import java.net.URI;
import java.net.URL;
import java.net.URLClassLoader;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Path;
import java.nio.file.StandardCopyOption;
import java.security.MessageDigest;
import java.util.ArrayList;
import java.util.Enumeration;
import java.util.HashMap;
import java.util.HashSet;
import java.util.HexFormat;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.Set;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.TimeUnit;
import java.util.zip.ZipEntry;
import java.util.zip.ZipFile;
import java.util.zip.ZipOutputStream;

/**
 * Dynamically downloads, DEX-to-JVM translates (via Apache-2.0 dex2jar), caches,
 * and loads external Android TVBox spider JARs in isolated child-first ClassLoaders.
 */
final class ExternalJarLoader {
    private static final long MAX_JAR_BYTES = 32L * 1024 * 1024;
    private static final long MAX_EXPANDED_BYTES = 96L * 1024 * 1024;
    private static final long RAW_ORIGIN_TTL_MS = TimeUnit.HOURS.toMillis(24);
    private static final long TMP_STALE_MS = TimeUnit.MINUTES.toMillis(5);
    private static final int MAX_LOADED_JARS = 12;
    private static final int MAX_CACHED_JVM_JARS = 32;
    private static final long MAX_CACHED_JVM_BYTES = 256L * 1024 * 1024;
    private static final String CONVERSION_RUNTIME_ID = conversionRuntimeId();
    private static final String[] GITHUB_MIRRORS = {
        "https://gh-proxy.com/",
        "https://cdn.gh-proxy.org/",
        "https://edgeone.gh-proxy.org/",
        "https://gh-proxy.org/",
        "https://ghfast.top/"
    };

    private static final OkHttpClient HTTP = new OkHttpClient.Builder()
        .connectTimeout(15, TimeUnit.SECONDS)
        .readTimeout(45, TimeUnit.SECONDS)
        .followRedirects(true)
        .followSslRedirects(false)
        .build();

    private final File cacheRoot;
    private final DesktopApplication app;
    private final Map<String, LoadedJar> loadedJars = new ConcurrentHashMap<>();
    private final Map<String, Object> jarLocks = new ConcurrentHashMap<>();

    ExternalJarLoader(DesktopApplication app) {
        this.app = app;
        this.cacheRoot = new File(app.getFilesDir(), "jar-cache");
        new File(cacheRoot, "raw").mkdirs();
        new File(cacheRoot, "raw-origin").mkdirs();
        new File(cacheRoot, "jvm").mkdirs();
        pruneCachesOnStartup();
    }

    private void pruneCachesOnStartup() {
        long staleBefore = System.currentTimeMillis() - TMP_STALE_MS;
        for (String sub : new String[]{"raw", "raw-origin", "jvm"}) {
            File dir = new File(cacheRoot, sub);
            File[] files = dir.listFiles();
            if (files == null) continue;
            for (File f : files) {
                if (f.isFile() && f.getName().endsWith(".tmp") && f.lastModified() < staleBefore) {
                    f.delete();
                }
            }
        }
        File jvmDir = new File(cacheRoot, "jvm");
        File[] jars = jvmDir.listFiles((d, name) -> name.endsWith(".jar"));
        if (jars == null || jars.length == 0) return;
        java.util.Arrays.sort(jars, java.util.Comparator.comparingLong(File::lastModified));
        long totalBytes = 0;
        for (File jar : jars) totalBytes += jar.length();
        int remaining = jars.length;
        for (File jar : jars) {
            if (remaining <= MAX_CACHED_JVM_JARS && totalBytes <= MAX_CACHED_JVM_BYTES) break;
            long len = jar.length();
            if (jar.delete()) {
                totalBytes -= len;
                remaining--;
            }
        }
    }

    ReflectiveSpider createSpider(String jarSpec, String api) throws Exception {
        LoadedJar jar = loadJar(jarSpec);
        Class<?> spiderClass = jar.resolveSpiderClass(api);
        if (spiderClass == null) {
            throw new ClassNotFoundException("Spider class not found in external jar for " + api);
        }
        Object instance = spiderClass.getDeclaredConstructor().newInstance();
        return new ReflectiveSpider(instance, jar.classLoader);
    }

    private LoadedJar loadJar(String rawSpec) throws Exception {
        ParsedSpec spec = parseSpec(rawSpec);
        String cacheKey = sha256Hex(spec.url + "|" + spec.algorithm + "|" + spec.digest);
        LoadedJar existing = loadedJars.get(cacheKey);
        if (existing != null) {
            existing.touch();
            return existing;
        }

        Object lock = jarLocks.computeIfAbsent(cacheKey, k -> new Object());
        synchronized (lock) {
            existing = loadedJars.get(cacheKey);
            if (existing != null) {
                existing.touch();
                return existing;
            }

            File rawFile = obtainRawJar(spec, cacheKey);
            validateArchive(rawFile);
            File resource = PortableResourceLoader.resolve(rawFile, new File(cacheRoot,"portable-resources"), HTTP);
            File jvmJar = materializeArchive(resource, resource.equals(rawFile) ? null : rawFile);
            Set<String> classNames = indexSpiderClasses(jvmJar);

            SpiderClassLoader loader = new SpiderClassLoader(
                new URL[]{jvmJar.toURI().toURL()},
                ExternalJarLoader.class.getClassLoader());

            ClassLoader prev = Thread.currentThread().getContextClassLoader();
            Thread.currentThread().setContextClassLoader(loader);
            try {
                tryInitExternalJar(loader);
                tryRegisterExternalProxy(loader);
            } finally {
                Thread.currentThread().setContextClassLoader(prev);
            }

            LoadedJar loaded = new LoadedJar(loader, classNames);
            loadedJars.put(cacheKey, loaded);
            evictLoadedJarsIfNeeded(cacheKey);
            return loaded;
        }
    }

    private void evictLoadedJarsIfNeeded(String keepKey) {
        if (loadedJars.size() <= MAX_LOADED_JARS) return;
        List<Map.Entry<String, LoadedJar>> entries = new ArrayList<>();
        for (Map.Entry<String, LoadedJar> entry : loadedJars.entrySet()) {
            if (!entry.getKey().equals(keepKey)) entries.add(entry);
        }
        entries.sort(java.util.Comparator.comparingLong(e -> e.getValue().lastAccessNanos));
        int toRemove = loadedJars.size() - MAX_LOADED_JARS;
        for (int i = 0; i < entries.size() && i < toRemove; i++) {
            String victimKey = entries.get(i).getKey();
            loadedJars.remove(victimKey);
            jarLocks.remove(victimKey);
        }
    }

    private void tryInitExternalJar(ClassLoader loader) {
        try {
            String name = "com.github.catvod.spider.Init";
            if (loader instanceof URLClassLoader urls && urls.findResource("com/github/catvod/spider/Init.class") == null) {
                if (urls.findResource("com/github/catvod/spider/InitOrigin.class") != null) name = "com.github.catvod.spider.InitOrigin";
                else if (urls.findResource("com/github/catvod/spider/AwInit.class") != null) name = "com.github.catvod.spider.AwInit";
            }
            Class<?> initClass = loader.loadClass(name);
            try {
                Method init = initClass.getDeclaredMethod("init", Context.class);
                init.setAccessible(true);
                init.invoke(null, app);
                return;
            } catch (NoSuchMethodException ignored) { }
            try {
                Method init = initClass.getDeclaredMethod("init", android.app.Application.class);
                init.setAccessible(true);
                init.invoke(null, app);
            } catch (NoSuchMethodException ignored) { }
        } catch (Throwable ignored) { }
    }

    private void tryRegisterExternalProxy(ClassLoader loader) {
        try {
            String name = loader instanceof URLClassLoader urls &&
                    urls.findResource("com/github/catvod/spider/ProxyOrigin.class") != null &&
                    urls.findResource("com/github/catvod/spider/Proxy.class") == null
                    ? "com.github.catvod.spider.ProxyOrigin" : "com.github.catvod.spider.Proxy";
            Class<?> proxyClass = loader.loadClass(name);
            Proxy.registerExternalProxy(proxyClass);
        } catch (Throwable ignored) { }
    }

    private File obtainRawJar(ParsedSpec spec, String cacheKey) throws IOException {
        if (spec.url.startsWith("file://")) {
            File local = new File(URI.create(spec.url));
            if (!local.isFile()) throw new IOException("Local spider jar not found: " + local);
            if (!matchesChecksum(spec, local)) {
                throw new IOException("Local spider JAR checksum does not match the source configuration");
            }
            return local;
        }
        boolean hasDigest = !spec.digest.isEmpty();
        File cached = new File(new File(cacheRoot, hasDigest ? "raw" : "raw-origin"), cacheKey + ".jar");
        File etagFile = hasDigest ? null : new File(cached.getParentFile(), cacheKey + ".etag");
        boolean cachedUsable = cached.isFile() && cached.length() > 128;
        if (cachedUsable) {
            if (hasDigest) {
                if (matchesChecksum(spec, cached)) {
                    return cached;
                }
                cachedUsable = false;
            } else if (System.currentTimeMillis() - cached.lastModified() < RAW_ORIGIN_TTL_MS) {
                return cached;
            }
        }
        String cachedEtag = null;
        if (cachedUsable && etagFile != null && etagFile.isFile()) {
            try { cachedEtag = Files.readString(etagFile.toPath(), StandardCharsets.UTF_8).trim(); }
            catch (IOException ignored) { cachedEtag = null; }
        }
        List<String> candidates = buildDownloadCandidates(spec);
        IOException lastError = null;
        for (String candidate : candidates) {
            try {
                DownloadResult downloaded = downloadBytes(candidate, cachedUsable ? cachedEtag : null);
                if (downloaded.notModified && cachedUsable) {
                    cached.setLastModified(System.currentTimeMillis());
                    return cached;
                }
                byte[] bytes = downloaded.bytes;
                if (!isZipArchive(bytes)) {
                    throw new IOException("Downloaded spider is not a valid JAR/ZIP archive: " + candidate);
                }
                if (hasDigest && !spec.digest.equalsIgnoreCase(digestBytes(spec.algorithm, bytes)))
                    throw new IOException("Spider JAR checksum does not match the source configuration");
                File tmp = new File(cached.getParentFile(), cached.getName() + "." + System.nanoTime() + ".tmp");
                try {
                    Files.write(tmp.toPath(), bytes);
                    Files.move(tmp.toPath(), cached.toPath(), StandardCopyOption.REPLACE_EXISTING);
                } finally {
                    Files.deleteIfExists(tmp.toPath());
                }
                if (etagFile != null) {
                    try {
                        if (downloaded.etag != null && !downloaded.etag.isEmpty()) {
                            Files.writeString(etagFile.toPath(), downloaded.etag, StandardCharsets.UTF_8);
                        } else {
                            Files.deleteIfExists(etagFile.toPath());
                        }
                    } catch (IOException ignored) { }
                }
                return cached;
            } catch (IOException ex) {
                lastError = ex;
            }
        }
        if (cachedUsable) {
            return cached;
        }
        throw lastError != null ? lastError : new IOException("Failed to download spider jar: " + spec.url);
    }

    private static List<String> buildDownloadCandidates(ParsedSpec spec) {
        List<String> list = new ArrayList<>();
        list.add(spec.url);
        String lower = spec.url.toLowerCase(Locale.ROOT);
        if ("SHA-256".equals(spec.algorithm) &&
                (lower.startsWith("https://raw.githubusercontent.com/") || lower.startsWith("https://github.com/"))) {
            for (String mirror : GITHUB_MIRRORS) {
                list.add(mirror + spec.url);
            }
        }
        return list;
    }

    private static boolean matchesChecksum(ParsedSpec spec, File file) throws IOException {
        if (file.length() > MAX_JAR_BYTES) return false;
        return spec.digest.isEmpty() || spec.digest.equalsIgnoreCase(digestFile(spec.algorithm, file));
    }

    private static void validateArchive(File file) throws IOException {
        long total = 0;
        try (java.util.jar.JarFile zip = new java.util.jar.JarFile(file)) {
            if (zip.size() > 20_000) throw new IOException("Spider JAR contains too many entries");
            var entries = zip.entries();
            while (entries.hasMoreElements()) {
                var entry = entries.nextElement();
                long size = entry.getSize();
                if (size < 0 || size > MAX_EXPANDED_BYTES - total)
                    throw new IOException("Expanded spider JAR exceeds size limit");
                if ("META-INF/MANIFEST.MF".equalsIgnoreCase(entry.getName()) && size > 1024 * 1024)
                    throw new IOException("Spider JAR manifest exceeds size limit");
                total += size;
            }
            var manifest = zip.getManifest();
            if (manifest != null && manifest.getMainAttributes().getValue("Class-Path") != null)
                throw new IOException("External JAR Class-Path is not supported");
        }
    }

    private record DownloadResult(byte[] bytes, String etag, boolean notModified) { }

    private static DownloadResult downloadBytes(String url, String ifNoneMatch) throws IOException {
        Request.Builder builder = new Request.Builder()
            .url(url)
            .header("User-Agent", "okhttp/4.12.0");
        if (ifNoneMatch != null && !ifNoneMatch.isEmpty()) {
            builder.header("If-None-Match", ifNoneMatch);
        }
        try (Response response = HTTP.newCall(builder.build()).execute()) {
            if (response.code() == 304) {
                return new DownloadResult(null, ifNoneMatch, true);
            }
            if (!response.isSuccessful() || response.body() == null) {
                throw new IOException("HTTP " + response.code() + " downloading " + url);
            }
            long len = response.body().contentLength();
            if (len > MAX_JAR_BYTES) throw new IOException("Spider JAR exceeds 32 MB limit");
            String etag = response.header("ETag");
            try (InputStream in = response.body().byteStream();
                 ByteArrayOutputStream out = new ByteArrayOutputStream()) {
                byte[] buf = new byte[16384];
                int read;
                long total = 0;
                while ((read = in.read(buf)) != -1) {
                    total += read;
                    if (total > MAX_JAR_BYTES) throw new IOException("Spider JAR exceeds 32 MB limit");
                    out.write(buf, 0, read);
                }
                return new DownloadResult(out.toByteArray(), etag, false);
            }
        }
    }

    File materializeArchive(File rawFile, File wrapperResources) throws IOException {
        validateArchive(rawFile);
        String contentHash = sha256File(rawFile);
        if (wrapperResources != null) {
            validateArchive(wrapperResources);
            contentHash = sha256Hex(contentHash + "|wrapper:" + sha256File(wrapperResources));
        }
        return ensureJvmJar(rawFile, contentHash, wrapperResources);
    }

    private File ensureJvmJar(File rawFile, String contentHash, File wrapperResources) throws IOException {
        List<String> dexEntries = new ArrayList<>();
        boolean hasClassFiles = false;
        try (ZipFile zip = new ZipFile(rawFile)) {
            Enumeration<? extends ZipEntry> entries = zip.entries();
            while (entries.hasMoreElements()) {
                String name = entries.nextElement().getName();
                if (name.endsWith(".dex") && !name.contains("/")) dexEntries.add(name);
                else if (name.endsWith(".class")) hasClassFiles = true;
            }
        }
        if (dexEntries.isEmpty() && hasClassFiles) {
            return rawFile;
        }

        // Frame inference also depends on the host's Android type hierarchy.
        File converted = new File(new File(cacheRoot, "jvm"), contentHash + "-portable-v10-" + CONVERSION_RUNTIME_ID + ".jar");
        if (converted.isFile() && converted.length() > 128) {
            return converted;
        }

        File tmpOut = new File(converted.getParentFile(), converted.getName() + "." + System.nanoTime() + ".tmp");
        List<Path> tempZips = new ArrayList<>();
        boolean complete = false;
        try (ZipFile sourceZip = new ZipFile(rawFile);
             ZipOutputStream outZip = new ZipOutputStream(new FileOutputStream(tmpOut))) {
            Set<String> written = new HashSet<>();

            // Translate every classes*.dex entry into JVM bytecode via Apache-2.0 dex2jar.
            // ZIP paths are case sensitive even on Windows. A disk directory silently
            // overwrites obfuscated classes such as merge/P0/e and merge/p0/e.
            PortableDexUnpacker.Payload portable = PortableDexUnpacker.unpackPayload(sourceZip);
            byte[] portableDex = portable == null ? null : portable.dex();
            if (dexEntries.isEmpty()) {
                if (portableDex == null) throw new IOException("Spider archive contains neither DEX nor JVM classes nor a recognized portable payload");
                dexEntries.add("classes.dex");
            }
            for (String dexName : dexEntries) {
                ZipEntry dexEntry = sourceZip.getEntry(dexName);
                if (dexEntry == null && portableDex == null) continue;
                byte[] dexBytes;
                if (portableDex != null) dexBytes = portableDex;
                else try (InputStream in = sourceZip.getInputStream(dexEntry)) { dexBytes = in.readNBytes((int)MAX_JAR_BYTES + 1); }
                if (dexBytes.length > MAX_JAR_BYTES) throw new IOException("Spider DEX exceeds size limit");
                Path singleZip = Files.createTempFile(converted.getParentFile().toPath(), "d2j-", ".jar");
                tempZips.add(singleZip);
                Files.delete(singleZip);
                try (var fs = java.nio.file.FileSystems.newFileSystem(
                        URI.create("jar:" + singleZip.toUri()), java.util.Map.of("create", "true"))) {
                    // SKIP_EXCEPTION discards catch/finally, including monitor release.
                    // Keep handlers so native failures cannot become leaked-monitor errors.
                    Dex2jar.from(DexConstructorNormalizer.reader(dexBytes)).skipExceptions(false).to(fs.getPath("/"));
                }
                try (ZipFile translated = new ZipFile(singleZip.toFile())) {
                    copyZipEntries(translated, outZip, written, false);
                }
                if (portableDex != null) break;
            }

            // Inner assets belong to the restored code. Keep them ahead of outer
            // wrapper assets; ZIP entry names retain their case on Windows.
            if (portable != null) for (var resource : portable.resources().entrySet()) {
                if (!written.add(resource.getKey())) continue;
                outZip.putNextEntry(new ZipEntry(resource.getKey()));
                outZip.write(resource.getValue());
                outZip.closeEntry();
            }
            // Copy original non-dex, non-signature resources (assets, properties, etc.)
            copyZipEntries(sourceZip, outZip, written, true);
            if (wrapperResources != null) try (var wrapper = new ZipFile(wrapperResources)) {
                copyZipEntries(wrapper, outZip, written, true);
            }
            complete = true;
        } finally {
            for (Path zip : tempZips) Files.deleteIfExists(zip);
            if (!complete) Files.deleteIfExists(tmpOut.toPath());
        }
        try {
            PortableNativeCryptoRewriter.rewrite(tmpOut);
            JvmFrameRepair.repair(tmpOut);
            try { Files.move(tmpOut.toPath(), converted.toPath()); }
            catch (java.nio.file.FileAlreadyExistsException completedByAnotherProcess) { /* Reuse the completed cache. */ }
        } finally { Files.deleteIfExists(tmpOut.toPath()); }
        return converted;
    }

    private static void copyZipEntries(ZipFile source, ZipOutputStream dest, Set<String> written, boolean skipDexAndMetaSig) throws IOException {
        Enumeration<? extends ZipEntry> entries = source.entries();
        byte[] buf = new byte[16384];
        while (entries.hasMoreElements()) {
            ZipEntry entry = entries.nextElement();
            if (entry.isDirectory()) continue;
            String name = entry.getName();
            if (skipDexAndMetaSig) {
                if (name.endsWith(".dex") || name.startsWith("META-INF/") && (name.endsWith(".SF") || name.endsWith(".DSA") || name.endsWith(".RSA"))) {
                    continue;
                }
            }
            if (!written.add(name)) continue;
            dest.putNextEntry(new ZipEntry(name));
            try (InputStream in = source.getInputStream(entry)) {
                int read;
                while ((read = in.read(buf)) != -1) dest.write(buf, 0, read);
            }
            dest.closeEntry();
        }
    }

    private static Set<String> indexSpiderClasses(File jarFile) {
        Set<String> names = new HashSet<>();
        try (ZipFile zip = new ZipFile(jarFile)) {
            Enumeration<? extends ZipEntry> entries = zip.entries();
            while (entries.hasMoreElements()) {
                String name = entries.nextElement().getName();
                if (name.startsWith("com/github/catvod/spider/") && name.endsWith(".class") && !name.contains("$")) {
                    names.add(name.substring(0, name.length() - 6).replace('/', '.'));
                }
            }
        } catch (IOException ignored) { }
        return names;
    }

    private static ParsedSpec parseSpec(String raw) {
        String[] parts = (raw == null ? "" : raw.trim()).split(";");
        String url = parts[0].trim();
        if (parts.length == 1) return new ParsedSpec(url, "", "");
        for (int i = 1; i < parts.length; i++) {
            String segment = parts[i].trim().toLowerCase(Locale.ROOT);
            if ("sha256".equals(segment)) {
                String digest = i + 1 < parts.length ? parts[i + 1].trim() : "";
                if (digest.matches("[0-9a-fA-F]{64}"))
                    return new ParsedSpec(url, "SHA-256", digest);
                throw new IllegalArgumentException("Invalid external JAR checksum spec");
            }
            if ("md5".equals(segment)) {
                String digest = i + 1 < parts.length ? parts[i + 1].trim() : "";
                if (digest.matches("[0-9a-fA-F]{32}"))
                    return new ParsedSpec(url, "MD5", digest);
                throw new IllegalArgumentException("Invalid external JAR checksum spec");
            }
        }
        // Reject unknown bare checksum methods on the second segment when not key=value metadata.
        if (parts.length >= 2 && !parts[1].contains("=") && !parts[1].isBlank()) {
            throw new IllegalArgumentException("Invalid external JAR checksum spec");
        }
        return new ParsedSpec(url, "", "");
    }

    private static boolean isZipArchive(byte[] bytes) {
        return bytes != null && bytes.length >= 4 && bytes[0] == 0x50 && bytes[1] == 0x4B;
    }

    private static String sha256Hex(String value) {
        try {
            MessageDigest md = MessageDigest.getInstance("SHA-256");
            return HexFormat.of().formatHex(md.digest(value.getBytes(StandardCharsets.UTF_8)));
        } catch (Exception ex) {
            throw new IllegalStateException(ex);
        }
    }

    private static String sha256File(File file) throws IOException {
        return digestFile("SHA-256", file);
    }

    private static String digestFile(String algorithm, File file) throws IOException {
        try {
            MessageDigest md = MessageDigest.getInstance(algorithm);
            try (InputStream in = Files.newInputStream(file.toPath())) {
                byte[] buf = new byte[16384];
                int read;
                while ((read = in.read(buf)) != -1) {
                    md.update(buf, 0, read);
                }
            }
            return HexFormat.of().formatHex(md.digest());
        } catch (IOException ex) {
            throw ex;
        } catch (Exception ex) {
            throw new IOException(ex);
        }
    }

    private static String digestBytes(String algorithm, byte[] bytes) {
        try {
            MessageDigest md = MessageDigest.getInstance(algorithm);
            return HexFormat.of().formatHex(md.digest(bytes));
        } catch (Exception ex) {
            throw new IllegalArgumentException(ex);
        }
    }

    private static String conversionRuntimeId() {
        try {
            Path origin = Path.of(ExternalJarLoader.class.getProtectionDomain().getCodeSource().getLocation().toURI());
            if (Files.isRegularFile(origin)) return sha256File(origin.toFile()).substring(0,16);
            MessageDigest digest = MessageDigest.getInstance("SHA-256");
            if (!Files.isDirectory(origin)) throw new IOException("Unknown engine code source");
            try (var files = Files.walk(origin)) {
                for (Path file : files.filter(p -> p.toString().endsWith(".class") && Files.isRegularFile(p) && !Files.isSymbolicLink(p)).sorted().toList()) {
                    digest.update(origin.relativize(file).toString().replace('\\','/').getBytes(StandardCharsets.UTF_8));
                    try (var input = Files.newInputStream(file)) {
                        byte[] buffer = new byte[16384]; int count;
                        while ((count = input.read(buffer)) != -1) digest.update(buffer,0,count);
                    }
                }
            }
            return HexFormat.of().formatHex(digest.digest()).substring(0,16);
        } catch (Exception unavailable) {
            // An unidentified in-memory engine must not reuse another engine's inferred frames.
            return "session-" + Long.toUnsignedString(System.nanoTime(),16);
        }
    }

    private record ParsedSpec(String url, String algorithm, String digest) { }

    private static final class LoadedJar {
        final SpiderClassLoader classLoader;
        final Set<String> spiderClasses;
        volatile long lastAccessNanos;

        LoadedJar(SpiderClassLoader classLoader, Set<String> spiderClasses) {
            this.classLoader = classLoader;
            this.spiderClasses = spiderClasses;
            this.lastAccessNanos = System.nanoTime();
        }

        void touch() {
            this.lastAccessNanos = System.nanoTime();
        }

        Class<?> resolveSpiderClass(String api) throws ClassNotFoundException {
            String base = api.startsWith("csp_") ? api.substring(4) : api;
            List<String> candidates = new ArrayList<>();
            candidates.add("com.github.catvod.spider." + base);
            if (base.endsWith("CAT") && base.length() > 3)
                candidates.add("com.github.catvod.spider." + base.substring(0, base.length() - 3));
            if (base.endsWith("Amns") && base.length() > 4)
                candidates.add("com.github.catvod.spider." + base.substring(0, base.length() - 4));
            if (base.endsWith("Guard") && base.length() > 5) {
                candidates.add("com.github.catvod.spider." + base.substring(0, base.length() - 5));
            } else {
                candidates.add("com.github.catvod.spider." + base + "Guard");
            }
            for (String fqcn : candidates) {
                try { return classLoader.loadClass(fqcn); }
                catch (ClassNotFoundException ignored) { }
            }
            String lowerBase = base.toLowerCase(Locale.ROOT);
            String strippedBase = lowerBase.endsWith("guard") ? lowerBase.substring(0, lowerBase.length() - 5) : lowerBase;
            for (String existing : spiderClasses) {
                String simple = existing.substring("com.github.catvod.spider.".length()).toLowerCase(Locale.ROOT);
                if (simple.equals(lowerBase) || simple.equals(strippedBase)) {
                    return classLoader.loadClass(existing);
                }
            }
            return null;
        }
    }

    /**
     * Child-first ClassLoader isolating external Android TVBox JARs from built-in compiled spiders
     * while delegating JDK, Android stubs, and core runtime libraries to the parent ClassLoader.
     */
    private static final class SpiderClassLoader extends URLClassLoader {
        private static final String[] PARENT_FIRST_PREFIXES = {
            "java.", "javax.", "jdk.", "sun.", "com.sun.",
            "org.w3c.", "org.xml.", "org.ietf.", "org.jcp.",
            "android.", "androidx.", "dalvik.",
            "okhttp3.", "okio.",
            "com.google.gson.", "org.json.",
            "org.jsoup.", "cn.wanghaomiao.",
            "fi.iki.elonen.",
            "org.apache.commons.",
            "org.bouncycastle.",
            "org.sqlite.",
            "org.slf4j.",
            "org.mozilla.universalchardet.",
            "com.google.zxing.",
            "tv.engine."
        };

        SpiderClassLoader(URL[] urls, ClassLoader parent) {
            super(urls, parent);
        }

        @Override
        protected Class<?> loadClass(String name, boolean resolve) throws ClassNotFoundException {
            synchronized (getClassLoadingLock(name)) {
                Class<?> loaded = findLoadedClass(name);
                if (loaded != null) return loaded;

                if (shouldDelegateToParent(name)) {
                    try {
                        loaded = getParent().loadClass(name);
                        if (resolve) resolveClass(loaded);
                        return loaded;
                    } catch (ClassNotFoundException ignored) { }
                }

                try {
                    loaded = findClass(name);
                    if (resolve) resolveClass(loaded);
                    return loaded;
                } catch (ClassNotFoundException ignored) {
                    loaded = getParent().loadClass(name);
                    if (resolve) resolveClass(loaded);
                    return loaded;
                }
            }
        }

        private static boolean shouldDelegateToParent(String name) {
            for (String prefix : PARENT_FIRST_PREFIXES) {
                if (name.startsWith(prefix)) return true;
            }
            return false;
        }
    }

    static final class ReflectiveSpider {
        private final Object instance;
        private final ClassLoader classLoader;

        ReflectiveSpider(Object instance, ClassLoader classLoader) {
            this.instance = instance;
            this.classLoader = classLoader;
        }

        void init(Context context, String ext) throws Exception {
            withContextLoader(() -> {
                if (invokeIfPresent("init", new Class<?>[]{Context.class, String.class}, context, ext != null ? ext : "")) return null;
                if (invokeIfPresent("init", new Class<?>[]{Context.class}, context)) return null;
                invokeIfPresent("init", new Class<?>[0]);
                return null;
            });
        }

        String homeContent(boolean filter) throws Exception {
            return withContextLoader(() -> {
                Object result = invoke("homeContent", new Class<?>[]{boolean.class}, filter);
                return result == null ? "" : String.valueOf(result);
            });
        }

        String homeVideoContent() throws Exception {
            return withContextLoader(() -> {
                Method m = findMethod("homeVideoContent");
                if (m == null) return "";
                Object result = invokeMethod(m);
                return result == null ? "" : String.valueOf(result);
            });
        }

        String categoryContent(String tid, String pg, boolean filter, HashMap<String, String> extend) throws Exception {
            return withContextLoader(() -> {
                Object result = invoke("categoryContent",
                    new Class<?>[]{String.class, String.class, boolean.class, HashMap.class},
                    tid, pg, filter, extend);
                return result == null ? "" : String.valueOf(result);
            });
        }

        String detailContent(List<String> ids) throws Exception {
            return withContextLoader(() -> {
                Object result = invoke("detailContent", new Class<?>[]{List.class}, ids);
                return result == null ? "" : String.valueOf(result);
            });
        }

        String searchContent(String keyword, boolean quick, String page) throws Exception {
            return withContextLoader(() -> {
                Method withPage = findMethod("searchContent", String.class, boolean.class, String.class);
                Method withoutPage = findMethod("searchContent", String.class, boolean.class);
                // Some site subclasses replace their parent's generic web search with a
                // two-argument API implementation. Respect that concrete override rather
                // than silently dispatching to the older inherited parser.
                boolean concreteTwo = withPage != null && withoutPage != null &&
                    withPage.getDeclaringClass() != withoutPage.getDeclaringClass() &&
                    withPage.getDeclaringClass().isAssignableFrom(withoutPage.getDeclaringClass());
                if (withPage != null && withPage.getDeclaringClass() != com.github.catvod.crawler.Spider.class && !concreteTwo) {
                    Object res = invokeMethod(withPage, keyword, quick, page);
                    return res == null ? "" : String.valueOf(res);
                }
                if (page == null || page.isEmpty() || "1".equals(page)) {
                    Object res = invoke("searchContent", new Class<?>[]{String.class, boolean.class}, keyword, quick);
                    return res == null ? "" : String.valueOf(res);
                }
                return "{\"list\":[]}";
            });
        }

        String playerContent(String flag, String id, List<String> vipFlags) throws Exception {
            return withContextLoader(() -> {
                Object result = invoke("playerContent", new Class<?>[]{String.class, String.class, List.class}, flag, id, vipFlags);
                return result == null ? "" : String.valueOf(result);
            });
        }

        void destroy() {
            try {
                withContextLoader(() -> {
                    invokeIfPresent("destroy", new Class<?>[0]);
                    return null;
                });
            } catch (Throwable ignored) { }
        }

        String liveContent(String url) throws Exception {
            return withContextLoader(() -> {
                Object result = invoke("liveContent", new Class<?>[]{String.class}, url);
                return result == null ? "" : String.valueOf(result);
            });
        }

        private <T> T withContextLoader(ThrowingSupplier<T> supplier) throws Exception {
            ClassLoader previous = Thread.currentThread().getContextClassLoader();
            Thread.currentThread().setContextClassLoader(classLoader);
            try {
                return supplier.get();
            } finally {
                Thread.currentThread().setContextClassLoader(previous);
            }
        }

        private boolean invokeIfPresent(String name, Class<?>[] types, Object... args) throws Exception {
            Method m = findMethod(name, types);
            if (m == null) return false;
            invokeMethod(m, args);
            return true;
        }

        private Object invoke(String name, Class<?>[] types, Object... args) throws Exception {
            Method m = findMethod(name, types);
            if (m == null) throw new NoSuchMethodException(instance.getClass().getName() + "." + name);
            return invokeMethod(m, args);
        }

        private Method findMethod(String name, Class<?>... types) {
            try {
                return instance.getClass().getMethod(name, types);
            } catch (NoSuchMethodException ignored) {
                for (Class<?> c = instance.getClass(); c != null; c = c.getSuperclass()) {
                    try {
                        Method m = c.getDeclaredMethod(name, types);
                        m.setAccessible(true);
                        return m;
                    } catch (NoSuchMethodException ignoredAgain) { }
                }
                return null;
            }
        }

        private Object invokeMethod(Method m, Object... args) throws Exception {
            try {
                m.setAccessible(true);
                return m.invoke(instance, args);
            } catch (InvocationTargetException ex) {
                Throwable cause = ex.getTargetException();
                if (cause instanceof Exception e) throw e;
                if (cause instanceof Error err) throw err;
                throw new RuntimeException(cause);
            }
        }

        @FunctionalInterface
        private interface ThrowingSupplier<T> {
            T get() throws Exception;
        }
    }
}
