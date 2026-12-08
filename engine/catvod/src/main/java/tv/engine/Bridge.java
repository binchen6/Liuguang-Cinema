package tv.engine;

import com.github.catvod.crawler.Spider;
import com.github.catvod.spider.Init;
import com.google.gson.JsonElement;
import com.google.gson.JsonObject;
import com.google.gson.JsonParser;
import com.google.gson.Strictness;
import com.google.gson.stream.JsonReader;
import com.google.gson.stream.JsonToken;
import com.google.gson.stream.JsonWriter;

import java.io.BufferedReader;
import java.io.FileDescriptor;
import java.io.FileOutputStream;
import java.io.IOException;
import java.io.InputStreamReader;
import java.io.PrintStream;
import java.io.PrintWriter;
import java.io.StringReader;
import java.io.StringWriter;
import java.io.UncheckedIOException;
import java.net.URLDecoder;
import java.nio.charset.StandardCharsets;
import java.security.Security;
import org.bouncycastle.jce.provider.BouncyCastleProvider;
import java.util.ArrayList;
import java.util.Comparator;
import java.util.HashMap;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.Objects;
import java.util.concurrent.CompletableFuture;
import java.util.concurrent.CompletionException;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.TimeUnit;

public final class Bridge {
    private record SpiderKey(String site, String api, String jar) { }

    private static final class SpiderEntry {
        final Object spider;
        final Object initLock = new Object();
        volatile boolean initialized;
        volatile String initializedExt;
        volatile long lastAccessNanos;

        SpiderEntry(Object spider) {
            this.spider = spider;
            this.lastAccessNanos = System.nanoTime();
        }

        void touch() {
            this.lastAccessNanos = System.nanoTime();
        }
    }

    private static final int MAX_SPIDERS = 64;
    private static final ConcurrentHashMap<SpiderKey, CompletableFuture<SpiderEntry>> SPIDERS = new ConcurrentHashMap<>();

    static {
        registerStandardJcaProviders();
    }

    public static void registerStandardJcaProviders() {
        try {
            if (Security.getProvider(BouncyCastleProvider.PROVIDER_NAME) == null) {
                Security.addProvider(new BouncyCastleProvider());
            }
        } catch (Throwable ignored) {
        }
    }

    public static void main(String[] args) throws Exception {
        registerStandardJcaProviders();
        PrintWriter ipc = new PrintWriter(new FileOutputStream(FileDescriptor.out), true, StandardCharsets.UTF_8);
        System.setOut(new PrintStream(new FileOutputStream(FileDescriptor.err), true, StandardCharsets.UTF_8));
        DesktopApplication app = new DesktopApplication();
        Init.init(app);
        ExternalJarLoader jarLoader = new ExternalJarLoader(app);
        ExecutorService workers = Executors.newFixedThreadPool(8, runnable -> {
            Thread thread = new Thread(runnable, "catvod-request");
            thread.setDaemon(true);
            return thread;
        });
        BufferedReader input = new BufferedReader(new InputStreamReader(new java.io.FileInputStream(FileDescriptor.in), StandardCharsets.UTF_8));
        int exitCode=0;
        try {
            String line;
            while ((line = input.readLine()) != null) {
                try {
                    JsonObject request = JsonParser.parseString(line).getAsJsonObject();
                    workers.submit(() -> handle(app, jarLoader, request, ipc));
                } catch (Throwable error) {
                    writeError(ipc, "", error);
                }
            }
        } catch(java.io.IOException error) {
            exitCode=1;System.err.println("[Bridge] IPC input closed with "+error.getClass().getSimpleName());
        } finally {
            // This JVM is owned by the IPC connection. Source SDKs may create their
            // own non-daemon pools, which must not keep orphaned proxy ports alive.
            workers.shutdown();
            try{if(!workers.awaitTermination(1,TimeUnit.MINUTES)){workers.shutdownNow();exitCode=1;}}
            catch(InterruptedException interrupted){workers.shutdownNow();Thread.currentThread().interrupt();exitCode=1;}
            ipc.flush();
            System.exit(exitCode);
        }
    }

    private static void handle(DesktopApplication app, ExternalJarLoader jarLoader, JsonObject request, PrintWriter ipc) {
        String requestId = text(request, "requestId");
        try {
            String api = request.get("api").getAsString();
            String ext = request.has("ext") && !request.get("ext").isJsonNull() ? request.get("ext").getAsString() : "";
            String jar = text(request, "jar");
            String site = text(request, "key");
            boolean externalBlocked = request.has("externalBlocked") && request.get("externalBlocked").getAsBoolean();
            SpiderKey spiderKey = new SpiderKey(site, api, jar);
            SpiderEntry entry = getOrCreateSpider(spiderKey, jarLoader, api, ext, jar, externalBlocked);
            String raw;
            try {
                raw = invokeSpider(app, entry, ext, request, ipc);
            } catch (Throwable ex) {
                if (entry.spider instanceof ExternalJarLoader.ReflectiveSpider && isNativeLibraryFailure(ex)) {
                    Spider builtinFallback = tryCreateBuiltin(api, ext);
                    if (builtinFallback != null) {
                        SpiderEntry fallbackEntry = new SpiderEntry(builtinFallback);
                        SPIDERS.put(spiderKey, CompletableFuture.completedFuture(fallbackEntry));
                        raw = invokeSpider(app, fallbackEntry, ext, request, ipc);
                    } else {
                        throw new NativeLibraryRequired(ex);
                    }
                } else {
                    throw ex;
                }
            }
            String serialized = formatSuccessResponse(requestId, raw);
            synchronized (ipc) {
                ipc.println(serialized);
                ipc.flush();
            }
        } catch (Throwable error) {
            writeError(ipc, requestId, error);
            System.err.println("[Bridge] Adapter failed: " + error.getClass().getSimpleName());
        }
    }

    private static SpiderEntry getOrCreateSpider(
            SpiderKey spiderKey,
            ExternalJarLoader jarLoader,
            String api,
            String ext,
            String jar,
            boolean externalBlocked) {
        CompletableFuture<SpiderEntry> existing = SPIDERS.get(spiderKey);
        if (existing == null) {
            CompletableFuture<SpiderEntry> pending = new CompletableFuture<>();
            existing = SPIDERS.putIfAbsent(spiderKey, pending);
            if (existing == null) {
                try {
                    Object created = create(jarLoader, api, ext, jar, externalBlocked);
                    SpiderEntry entry = new SpiderEntry(created);
                    pending.complete(entry);
                    evictSpidersIfNeeded(spiderKey);
                    return entry;
                } catch (Throwable error) {
                    SPIDERS.remove(spiderKey, pending);
                    pending.completeExceptionally(error);
                    rethrowUnchecked(error);
                }
            }
        }
        try {
            SpiderEntry entry = existing.join();
            entry.touch();
            return entry;
        } catch (CompletionException ce) {
            rethrowUnchecked(ce.getCause() != null ? ce.getCause() : ce);
            throw ce;
        }
    }

    private static void evictSpidersIfNeeded(SpiderKey keepKey) {
        if (SPIDERS.size() <= MAX_SPIDERS) return;
        List<Map.Entry<SpiderKey, SpiderEntry>> candidates = new ArrayList<>();
        for (Map.Entry<SpiderKey, CompletableFuture<SpiderEntry>> item : SPIDERS.entrySet()) {
            if (item.getKey().equals(keepKey)) continue;
            CompletableFuture<SpiderEntry> future = item.getValue();
            if (future.isDone() && !future.isCompletedExceptionally()) {
                SpiderEntry entry = future.getNow(null);
                if (entry != null) candidates.add(Map.entry(item.getKey(), entry));
            }
        }
        candidates.sort(Comparator.comparingLong(e -> e.getValue().lastAccessNanos));
        int toRemove = SPIDERS.size() - MAX_SPIDERS;
        for (int i = 0; i < candidates.size() && i < toRemove; i++) {
            Map.Entry<SpiderKey, SpiderEntry> victim = candidates.get(i);
            CompletableFuture<SpiderEntry> removed = SPIDERS.remove(victim.getKey());
            if (removed != null && removed.isDone() && !removed.isCompletedExceptionally()) {
                SpiderEntry entry = removed.getNow(null);
                if (entry != null) destroyQuietly(entry.spider);
            }
        }
    }

    private static void destroyQuietly(Object spider) {
        try {
            if (spider instanceof ExternalJarLoader.ReflectiveSpider external) {
                external.destroy();
            } else if (spider instanceof Spider builtin) {
                builtin.destroy();
            }
        } catch (Throwable ignored) { }
    }

    @SuppressWarnings("unchecked")
    private static <T extends Throwable> void rethrowUnchecked(Throwable error) throws T {
        throw (T) error;
    }

    private static String formatSuccessResponse(String requestId, String raw) {
        if (raw == null) {
            JsonObject response = new JsonObject();
            response.addProperty("requestId", requestId);
            response.addProperty("success", true);
            response.add("data", null);
            return response.toString();
        }
        String trimmed = raw.trim();
        if (isCompactValidJson(trimmed)) {
            int capacity = 48 + (requestId != null ? requestId.length() : 0) + trimmed.length();
            StringWriter sw = new StringWriter(capacity);
            try (JsonWriter writer = new JsonWriter(sw)) {
                writer.beginObject();
                writer.name("requestId").value(requestId);
                writer.name("success").value(true);
                writer.name("data").jsonValue(trimmed);
                writer.endObject();
            } catch (IOException never) {
                throw new UncheckedIOException(never);
            }
            return sw.toString();
        }
        JsonObject response = new JsonObject();
        response.addProperty("requestId", requestId);
        response.addProperty("success", true);
        try { response.add("data", JsonParser.parseString(raw)); }
        catch (Exception ignored) { response.addProperty("data", raw); }
        return response.toString();
    }

    private static boolean isCompactValidJson(String trimmed) {
        if (trimmed.isEmpty()) return false;
        char first = trimmed.charAt(0);
        if (first != '{' && first != '[') return false;
        if (trimmed.indexOf('\n') >= 0 || trimmed.indexOf('\r') >= 0) return false;
        try (JsonReader reader = new JsonReader(new StringReader(trimmed))) {
            reader.setStrictness(Strictness.STRICT);
            reader.skipValue();
            return reader.peek() == JsonToken.END_DOCUMENT;
        } catch (Exception ignored) {
            return false;
        }
    }

    private static String invokeSpider(DesktopApplication app, SpiderEntry entry, String ext, JsonObject request, PrintWriter ipc) throws Exception {
        Object spider = entry.spider;
        if (!entry.initialized || !Objects.equals(entry.initializedExt, ext)) {
            synchronized (entry.initLock) {
                if (!entry.initialized || !Objects.equals(entry.initializedExt, ext)) {
                    if (spider instanceof ExternalJarLoader.ReflectiveSpider external) {
                        external.init(app, ext);
                    } else if (spider instanceof Spider builtin) {
                        builtin.init(app, ext);
                    }
                    entry.initializedExt = ext;
                    entry.initialized = true;
                }
            }
        }
        if (request.has("reportPreparation") && request.get("reportPreparation").getAsBoolean()) {
            var prepared = new JsonObject();
            prepared.addProperty("requestId", text(request, "requestId"));
            prepared.addProperty("event", "prepared");
            synchronized (ipc) {
                ipc.println(prepared);
                ipc.flush();
            }
        }
        String action = request.get("action").getAsString();
        if (spider instanceof ExternalJarLoader.ReflectiveSpider external) {
            return dispatchExternal(external, action, request);
        }
        return dispatchBuiltin((Spider) spider, action, request);
    }

    private static boolean isNativeLibraryFailure(Throwable error) {
        Throwable cur = error;
        for (int depth = 0; cur != null && depth < 10; depth++) {
            if (cur instanceof UnsatisfiedLinkError || cur instanceof NativeLibraryRequired) return true;
            cur = cur.getCause();
        }
        return false;
    }

    private static String dispatchBuiltin(Spider spider, String action, JsonObject request) throws Exception {
        return switch (action) {
            case "home" -> homeBuiltin(spider);
            case "category" -> spider.categoryContent(text(request, "tid"), text(request, "pg"), true, extend(request));
            case "detail" -> spider.detailContent(List.of(text(request, "id")));
            case "search" -> searchBuiltin(spider,
                    request.has("keyword") ? text(request, "keyword") : text(request, "key"),
                    text(request, "pg"));
            case "play" -> spider.playerContent(text(request, "flag"), text(request, "id"), new ArrayList<>());
            case "live" -> invokeLiveBuiltin(spider, text(request, "url"));
            default -> throw new IllegalArgumentException("Unknown action: " + action);
        };
    }

    private static String invokeLiveBuiltin(Spider spider, String url) throws Exception {
        try {
            var m = spider.getClass().getMethod("liveContent", String.class);
            Object res = m.invoke(spider, url);
            return res == null ? "" : String.valueOf(res);
        } catch (NoSuchMethodException ignored) {
            return "";
        }
    }

    private static String dispatchExternal(ExternalJarLoader.ReflectiveSpider spider, String action, JsonObject request) throws Exception {
        return switch (action) {
            case "home" -> homeExternal(spider);
            case "category" -> spider.categoryContent(text(request, "tid"), text(request, "pg"), true, extend(request));
            case "detail" -> spider.detailContent(List.of(text(request, "id")));
            case "search" -> spider.searchContent(
                    request.has("keyword") ? text(request, "keyword") : text(request, "key"),
                    false,
                    text(request, "pg"));
            case "play" -> spider.playerContent(text(request, "flag"), text(request, "id"), new ArrayList<>());
            case "live" -> spider.liveContent(text(request, "url"));
            default -> throw new IllegalArgumentException("Unknown action: " + action);
        };
    }

    private static void writeError(PrintWriter ipc, String id, Throwable error) {
        JsonObject response = errorResponse(id, error);
        synchronized (ipc) {
            ipc.println(response);
            ipc.flush();
        }
    }

    static JsonObject errorResponse(String id, Throwable error) {
        JsonObject response = new JsonObject();
        response.addProperty("requestId", id);
        response.addProperty("success", false);
        response.addProperty("errorCode", isNativeLibraryFailure(error) ? "android-native-library" :
                error instanceof ExternalCodeDisabled ? "external-code-disabled" : "adapter-error");
        Throwable cause = error;
        java.util.Set<Throwable> seen = java.util.Collections.newSetFromMap(new java.util.IdentityHashMap<>());
        for (int depth = 0; depth < 16 && cause.getCause() != null && seen.add(cause); depth++) cause = cause.getCause();
        response.addProperty("errorType", cause.getClass().getSimpleName());
        for (StackTraceElement frame : cause.getStackTrace()) {
            String owner = frame.getClassName();
            if (!owner.startsWith("com.github.catvod.") && !owner.startsWith("tv.engine.")) continue;
            String site = owner + "." + frame.getMethodName() + (frame.getLineNumber() >= 0 ? ":" + frame.getLineNumber() : "");
            if (site.length() <= 320) response.addProperty("errorSite", site);
            break;
        }
        // A missing class name is useful for compatibility work. Arbitrary exception
        // messages may contain source credentials, so never send them through IPC.
        if (cause instanceof NoClassDefFoundError || cause instanceof ClassNotFoundException) {
            String symbol = cause.getMessage();
            if (symbol != null && symbol.matches("(?:android|androidx|dalvik|com|org|java|javax|kotlin|kotlinx|okio|okhttp3)[/.][A-Za-z0-9_$/.]{1,220}"))
                response.addProperty("errorSymbol", symbol);
        }
        if (cause instanceof NoSuchMethodError || cause instanceof NoSuchFieldError) {
            String member = cause.getMessage();
            if (member != null && member.length() <= 360) {
                if (member.startsWith("'") && member.endsWith("'")) member = member.substring(1, member.length() - 1);
                String name = "[A-Za-z_$][A-Za-z0-9_.$]*(?:\\[\\])*";
                String owner = "(?:android|androidx|dalvik|com|org|java|javax|kotlin|kotlinx|okio|okhttp3)(?:\\.[A-Za-z_$][A-Za-z0-9_$]*)+";
                String method = "(?:" + name + " )?" + owner + "\\.[A-Za-z_$<>][A-Za-z0-9_$<>]*\\((?:" + name + "(?:, ?" + name + ")*)?\\)";
                String field = name + " " + owner + "\\.[A-Za-z_$][A-Za-z0-9_$]*";
                if (member.matches(method) || member.matches(field)) response.addProperty("errorMember", member);
            }
        }
        return response;
    }

    private static String homeBuiltin(Spider spider) throws Exception {
        String raw = spider.homeContent(true);
        if (raw == null || raw.isBlank()) return spider.homeVideoContent();
        if (spider.getClass().getMethod("homeVideoContent").getDeclaringClass() == Spider.class) return raw;
        return mergeHomeVideos(raw, spider::homeVideoContent);
    }

    private static String homeExternal(ExternalJarLoader.ReflectiveSpider spider) throws Exception {
        String raw = spider.homeContent(true);
        if (raw == null || raw.isBlank()) return spider.homeVideoContent();
        return mergeHomeVideos(raw, spider::homeVideoContent);
    }

    private static String mergeHomeVideos(String raw, ThrowingStringSupplier supplementalLoader) {
        try {
            JsonElement primary = JsonParser.parseString(raw);
            if (!primary.isJsonObject() || hasVideos(primary.getAsJsonObject())) return raw;
            String extra = supplementalLoader.get();
            if (extra == null || extra.isBlank()) return raw;
            JsonElement supplemental = JsonParser.parseString(extra);
            if (supplemental.isJsonObject() && hasVideos(supplemental.getAsJsonObject())) {
                primary.getAsJsonObject().add("list", supplemental.getAsJsonObject().get("list"));
                return primary.toString();
            }
        } catch (Exception ignored) {
            // A supplemental response must not discard the primary site's categories.
        }
        return raw;
    }

    private static boolean hasVideos(JsonObject response) {
        JsonElement list = response.get("list");
        return list != null && list.isJsonArray() && list.getAsJsonArray().size() > 0;
    }

    private static String searchBuiltin(Spider spider, String keyword, String page) throws Exception {
        if (spider.getClass().getMethod("searchContent", String.class, boolean.class, String.class)
                .getDeclaringClass() != Spider.class) {
            return spider.searchContent(keyword, false, page);
        }
        if (page.isEmpty() || page.equals("1")) return spider.searchContent(keyword, false);
        return "{\"list\":[]}";
    }

    private static boolean hasConfiguredSite(String ext) {
        if (ext == null || ext.isBlank()) return false;
        try {
            JsonElement root = JsonParser.parseString(ext);
            if (!root.isJsonObject()) return false;
            JsonElement site = root.getAsJsonObject().get("site");
            if (site == null || site.isJsonNull()) return false;
            if (site.isJsonArray()) return site.getAsJsonArray().size() > 0;
            return site.isJsonPrimitive() && !site.getAsString().isBlank();
        } catch (Exception ignored) {
            return false;
        }
    }

    private static Spider tryCreateBuiltin(String api, String ext) {
        try {
            if (api.startsWith("http")) {
                String script = ext;
                try { script = URLDecoder.decode(ext, StandardCharsets.UTF_8); } catch (Exception ignored) { }
                if (script.contains("虎牙.js")) return new com.github.catvod.spider.Huya();
                if (script.contains("斗鱼直播.js")) return new com.github.catvod.spider.Douyu();
                if (script.contains("兔小贝.js")) return new com.github.catvod.spider.Tuxiaobei();
                return null;
            }
            String name = api.startsWith("csp_") ? api.substring(4) : api;
            if (name.endsWith("Guard")) name = name.substring(0, name.length() - 5);
            if ((name.equalsIgnoreCase("jianpian") || name.equalsIgnoreCase("jpj")) && hasConfiguredSite(ext)) return new com.github.catvod.spider.JianpianModern();
            name = switch (name.toLowerCase(Locale.ROOT)) {
                case "wogg" -> "Wogg";
                case "sixv" -> "Xb6v";
                case "jpj", "jianpian" -> "Jianpian";
                case "newcz", "cz" -> "ChangZhang";
                case "doudou", "douban", "piandan" -> "Douban";
                case "alllive", "livegz" -> "Live88";
                case "music" -> "Kugou";
                case "sssp" -> "ShortVideo";
                case "yueting" -> "AudioBook";
                case "bpanso" -> "PanTa";
                case "aidj" -> "ShortDrama";
                case "tuxiaobei" -> "Tuxiaobei";
                case "wwys", "nmyswv" -> "Nmyswv";
                default -> name;
            };
            Class<?> type = Class.forName("com.github.catvod.spider." + name);
            return (Spider) type.getDeclaredConstructor().newInstance();
        } catch (Throwable ignored) {
            return null;
        }
    }

    private static Object create(ExternalJarLoader jarLoader, String api, String ext, String jar, boolean externalBlocked) {
        // Prefer desktop-verified built-in Java spiders first to avoid downloading/DEX-translating
        // multi-MB Android ARM (.so) JARs when a fast native desktop implementation already exists.
        Spider builtin = tryCreateBuiltin(api, ext);
        if (builtin != null) return builtin;
        if (externalBlocked) throw new ExternalCodeDisabled();

        Throwable externalError = null;
        if (jar != null && !jar.isBlank() && api.startsWith("csp_")) {
            try {
                return jarLoader.createSpider(jar, api);
            } catch (Throwable ex) {
                externalError = ex;
            }
        }

        if (externalError != null) {
            if (isNativeLibraryFailure(externalError)) {
                throw new NativeLibraryRequired(externalError);
            }
            throw new IllegalStateException("External jar and built-in fallback both failed for " + api + ": " + externalError.getMessage(), externalError);
        }
        throw new IllegalStateException("No compatible public spider implementation for " + api);
    }

    private static final class ExternalCodeDisabled extends RuntimeException { }

    private static final class NativeLibraryRequired extends RuntimeException {
        NativeLibraryRequired(Throwable cause) { super(cause); }
    }

    private static String text(JsonObject object, String name) {
        return object.has(name) && !object.get(name).isJsonNull() ? object.get(name).getAsString() : "";
    }

    private static HashMap<String, String> extend(JsonObject object) {
        HashMap<String, String> result = new HashMap<>();
        if (object.has("extend") && object.get("extend").isJsonObject()) {
            for (Map.Entry<String, JsonElement> entry : object.getAsJsonObject("extend").entrySet()) {
                result.put(entry.getKey(), entry.getValue().getAsString());
            }
        }
        return result;
    }

    @FunctionalInterface
    private interface ThrowingStringSupplier {
        String get() throws Exception;
    }
}
