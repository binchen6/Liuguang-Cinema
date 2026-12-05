package tv.engine;

import com.github.catvod.crawler.Spider;
import com.github.catvod.spider.Init;
import com.google.gson.JsonElement;
import com.google.gson.JsonObject;
import com.google.gson.JsonParser;

import java.io.BufferedReader;
import java.io.FileDescriptor;
import java.io.FileOutputStream;
import java.io.InputStreamReader;
import java.io.PrintStream;
import java.io.PrintWriter;
import java.net.URLDecoder;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.Objects;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.TimeUnit;

public final class Bridge {
    private record SpiderKey(String site, String api, String jar) { }
    private static final Map<SpiderKey, Object> SPIDERS = new ConcurrentHashMap<>();
    private static final Map<Object, String> EXTENSIONS = new ConcurrentHashMap<>();

    public static void main(String[] args) throws Exception {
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
            Object spider = SPIDERS.computeIfAbsent(spiderKey, key -> create(jarLoader, api, ext, jar, externalBlocked));
            String raw;
            try {
                raw = invokeSpider(app, spider, ext, request, ipc);
            } catch (Throwable ex) {
                if (spider instanceof ExternalJarLoader.ReflectiveSpider && isNativeLibraryFailure(ex)) {
                    Spider builtinFallback = tryCreateBuiltin(api, ext);
                    if (builtinFallback != null) {
                        SPIDERS.put(spiderKey, builtinFallback);
                        raw = invokeSpider(app, builtinFallback, ext, request, ipc);
                    } else {
                        throw new NativeLibraryRequired(ex);
                    }
                } else {
                    throw ex;
                }
            }
            JsonObject response = new JsonObject();
            response.addProperty("requestId", requestId);
            response.addProperty("success", true);
            try { response.add("data", raw == null ? null : JsonParser.parseString(raw)); }
            catch (Exception ignored) { response.addProperty("data", raw); }
            synchronized (ipc) {
                ipc.println(response);
                ipc.flush();
            }
        } catch (Throwable error) {
            writeError(ipc, requestId, error);
            System.err.println("[Bridge] Adapter failed: " + error.getClass().getSimpleName());
        }
    }

    private static String invokeSpider(DesktopApplication app, Object spider, String ext, JsonObject request, PrintWriter ipc) throws Exception {
        synchronized (spider) {
            if (!Objects.equals(EXTENSIONS.get(spider), ext)) {
                if (spider instanceof ExternalJarLoader.ReflectiveSpider external) {
                    external.init(app, ext);
                } else if (spider instanceof Spider builtin) {
                    builtin.init(app, ext);
                }
                EXTENSIONS.put(spider, ext);
            }
            if(request.has("reportPreparation")&&request.get("reportPreparation").getAsBoolean()) {
                var prepared=new JsonObject();prepared.addProperty("requestId",text(request,"requestId"));prepared.addProperty("event","prepared");
                synchronized(ipc){ipc.println(prepared);ipc.flush();}
            }
            String action = request.get("action").getAsString();
            if (spider instanceof ExternalJarLoader.ReflectiveSpider external) {
                return dispatchExternal(external, action, request);
            }
            return dispatchBuiltin((Spider) spider, action, request);
        }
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
