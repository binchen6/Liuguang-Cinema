package com.github.catvod.crawler;

import com.github.catvod.spider.Proxy;
import com.google.gson.JsonArray;

/** Desktop host contract for external CatVod spiders that optionally probe SpiderApi. */
public class SpiderApi {
    public void log(String message) {
        if (message != null && !message.isEmpty()) {
            android.util.Log.d("SpiderApi", message);
        }
    }

    public String getPort() {
        return String.valueOf(Proxy.getPort());
    }

    public String getAddress(boolean local) {
        return "http://127.0.0.1:" + Proxy.getPort();
    }

    public String multiReq(JsonArray requests) {
        return "[]";
    }

    public String webParse(String url, String script) {
        return "";
    }
}
