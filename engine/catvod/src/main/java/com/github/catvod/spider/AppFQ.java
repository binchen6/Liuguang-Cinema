package com.github.catvod.spider;

import java.util.HashMap;

public final class AppFQ {
    private AppFQ() {
    }

    public static HashMap<String, String> b() {
        HashMap<String, String> headers = new HashMap<>();
        headers.put("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/158.0.0.0 Safari/537.36");
        headers.put("Accept", "application/json, text/plain, */*");
        headers.put("Accept-Language", "zh-CN,zh;q=0.9");
        headers.put("Content-Type", "application/json;charset=UTF-8");
        headers.put("Referer", "https://www.huazidm.com/");
        return headers;
    }
}
