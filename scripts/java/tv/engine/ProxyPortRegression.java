package tv.engine;

import com.github.catvod.spider.Proxy;
import java.io.ByteArrayInputStream;
import java.net.URI;
import java.nio.charset.StandardCharsets;
import java.util.Map;

public final class ProxyPortRegression {
    static int checks;
    static void check(boolean value, String name) {
        if (!value) throw new AssertionError(name);
        checks++;
        System.out.println("PASS " + name);
    }
    public static class Obfuscated {
        static int a;
        static int unrelated = 41;
        static void initialize() { if (a <= 0) a = 9978; }
        public static int getPort() { initialize(); return a; }
        public static Object[] proxy(Map<String, String> params) {
            if (!"fixture".equals(params.get("do"))) return null;
            return new Object[] {200, "text/plain", new ByteArrayInputStream("fixture-body".getBytes(StandardCharsets.UTF_8))};
        }
    }
    public static class Named { static int port; public static int getPort() { return port; } }
    public static class Computed { static int port = 40; public static int getPort() { return port + 1; } }
    public static class Constant { public static int getPort() { return 9978; } }
    public static class UrlOnly {
        static int obscure;
        public static String getUrl(){int port=obscure;return new StringBuilder("http://127.0.0.1:").append(port).append("/proxy").toString();}
        public static Object[] proxy(Map<String,String> params){return Obfuscated.proxy(params);}
    }
    public static class CalculatedUrl {
        static int a=17;
        public static String getUrl(){return new StringBuilder("http://127.0.0.1:").append(a+1).append("/proxy").toString();}
        public static Object[] proxy(Map<String,String> params){return null;}
    }
    public static class RemoteUrl {
        static int a=19;
        public static String getUrl(){return new StringBuilder("http://example.invalid:").append(a).append("/proxy").toString();}
        public static Object[] proxy(Map<String,String> params){return null;}
    }
    public static class WrongPath {
        static int a=23;
        public static String getUrl(){return new StringBuilder("http://127.0.0.1:").append(a).append("/unrelated").toString();}
        public static Object[] proxy(Map<String,String> params){return null;}
    }
    public static class QueryUrl {
        static int a=29;
        public static String getUrl(){return new StringBuilder("http://127.0.0.1:").append(a).append("/proxy?token=fixture").toString();}
        public static Object[] proxy(Map<String,String> params){return null;}
    }
    public static class InvalidExplicit {
        static int a=31;
        public static int getPort(){return a+1;}
        public static String getUrl(){return new StringBuilder("http://127.0.0.1:").append(a).append("/proxy").toString();}
        public static Object[] proxy(Map<String,String> params){return null;}
    }
    public static class NoHandler {
        static int a=37;
        public static String getUrl(){return new StringBuilder("http://127.0.0.1:").append(a).append("/proxy").toString();}
    }
    public static void main(String[] args) throws Exception {
        check(ExternalProxyPort.bind(Obfuscated.class, 43210) && Obfuscated.getPort() == 43210 && Obfuscated.unrelated == 41,
                "An obfuscated port getter binds only its proven backing field");
        check(ExternalProxyPort.bind(Named.class, 43211) && Named.getPort() == 43211, "A standard port getter retains compatibility");
        check(!ExternalProxyPort.bind(Computed.class, 43212) && Computed.port == 40,
                "A computed getter cannot authorize mutation of unrelated configuration");
        check(!ExternalProxyPort.bind(Constant.class, 43213), "A constant endpoint is not patched heuristically");
        boolean invalid = false;
        try { ExternalProxyPort.bind(Named.class, 0); } catch (IllegalArgumentException expected) { invalid = true; }
        check(invalid && Named.getPort() == 43211, "Invalid ports preserve the previous binding");
        check(ExternalProxyPort.bind(UrlOnly.class,43213)&&UrlOnly.obscure==43213&&UrlOnly.getUrl().equals("http://127.0.0.1:43213/proxy"),
                "A URL-only SDK binds the proven integer flowing through locals to its proxy endpoint");
        check(!ExternalProxyPort.bind(CalculatedUrl.class,43214)&&CalculatedUrl.a==17,"URL arithmetic cannot authorize changing an unrelated integer");
        check(!ExternalProxyPort.bind(RemoteUrl.class,43214)&&RemoteUrl.a==19,"A non-loopback endpoint rejects the binding and restores its previous field");
        check(!ExternalProxyPort.bind(WrongPath.class,43214)&&WrongPath.a==23,"An unrelated local path rejects the binding and restores its previous field");
        check(!ExternalProxyPort.bind(QueryUrl.class,43214)&&QueryUrl.a==29,"Endpoint query parameters cannot be silently accepted as the host proxy protocol");
        check(!ExternalProxyPort.bind(InvalidExplicit.class,43214)&&InvalidExplicit.a==31,"URL fallback cannot weaken a rejected explicit port getter");
        check(!ExternalProxyPort.bind(NoHandler.class,43214)&&NoHandler.a==37,"A URL method without the actual proxy handler is not a proxy contract");
        Proxy.registerExternalProxy(Obfuscated.class);
        check(Obfuscated.getPort() == Proxy.getPort(), "An external adapter shares the actual managed proxy listener");
        try (var body = URI.create("http://127.0.0.1:" + Obfuscated.getPort() + "/proxy?do=fixture").toURL().openStream()) {
            check(new String(body.readAllBytes(), StandardCharsets.UTF_8).equals("fixture-body"),
                    "A request at the adapter port reaches its registered handler");
        }
        Proxy.registerExternalProxy(UrlOnly.class);
        check(UrlOnly.obscure==Proxy.getPort(),"A URL-only SDK advertises the actual listener instead of the Android fixed port");
        try(var body=URI.create(UrlOnly.getUrl()+"?do=fixture").toURL().openStream()) {
            check(new String(body.readAllBytes(),StandardCharsets.UTF_8).equals("fixture-body"),"An actual request to the URL-only SDK reaches its registered handler");
        }
        if(args.length>1) {
            System.setProperty("tv.spider.dataDir",args[1]);
            var spider=new ExternalJarLoader(new DesktopApplication()).createSpider(java.nio.file.Path.of(args[0]).toUri().toString(),"csp_PianDiGuard");
            var sourceLoader=spider.getClass().getDeclaredField("classLoader");sourceLoader.setAccessible(true);
            var sourceType=Class.forName("com.github.catvod.spider.ProxyOrigin",true,(ClassLoader)sourceLoader.get(spider));
            check(ExternalProxyPort.bind(sourceType,Proxy.getPort()),"The supplied Fantaitang SDK proves its obfuscated URL port through actual data flow");
            var endpoint=URI.create((String)sourceType.getMethod("getUrl").invoke(null));
            check(endpoint.getPort()==Proxy.getPort()&&endpoint.getHost().equals("127.0.0.1"),"The actual Fantaitang proxy advertises the desktop listener");
            try(var body=URI.create(endpoint+"?do=ck").toURL().openStream()) {
                check(new String(body.readAllBytes(),StandardCharsets.UTF_8).equals("ok"),"The actual SDK's check protocol reaches the desktop proxy over HTTP");
            }
        }
        System.out.println(checks + " proxy checks passed");
        System.exit(0);
    }
}
