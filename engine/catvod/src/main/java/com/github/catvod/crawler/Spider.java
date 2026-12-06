package com.github.catvod.crawler;

import android.content.Context;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import java.util.concurrent.TimeUnit;
import okhttp3.Dns;
import okhttp3.OkHttpClient;

/** Desktop implementation of the CatVod host contract used by built-in and external adapters. */
public abstract class Spider {
    private static final class Network {
        private static final OkHttpClient CLIENT = new OkHttpClient.Builder().dns(Dns.SYSTEM)
                .connectTimeout(30, TimeUnit.SECONDS).readTimeout(30, TimeUnit.SECONDS)
                .writeTimeout(30, TimeUnit.SECONDS).build();
    }

    public void init(Context context) throws Exception { }
    public void init(Context context, String extend) throws Exception { init(context); }
    public void initApi(SpiderApi api) { }
    public String homeContent(boolean filter) throws Exception { return ""; }
    public String homeVideoContent() throws Exception { return ""; }
    public String categoryContent(String tid, String pg, boolean filter, HashMap<String, String> extend) throws Exception { return ""; }
    public String detailContent(List<String> ids) throws Exception { return ""; }
    public String searchContent(String key, boolean quick) throws Exception { return ""; }
    public String searchContent(String key, boolean quick, String pg) throws Exception { return ""; }
    public String playerContent(String flag, String id, List<String> vipFlags) throws Exception { return ""; }
    public boolean manualVideoCheck() throws Exception { return false; }
    public boolean isVideoFormat(String url) throws Exception { return false; }
    public Object[] proxyLocal(Map<String, String> params) throws Exception { return null; }
    public void destroy() { }

    // Android clients inject these host services. Returning null here crashes
    // external adapters that legitimately require the public Spider contract.
    public static Dns safeDns() { return Dns.SYSTEM; }
    public static OkHttpClient client() { return Network.CLIENT; }
}
