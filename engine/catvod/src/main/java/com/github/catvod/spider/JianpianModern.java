package com.github.catvod.spider;

import android.content.Context;

import com.github.catvod.bean.Class;
import com.github.catvod.bean.Result;
import com.github.catvod.bean.Vod;
import com.github.catvod.crawler.Spider;
import com.github.catvod.net.OkHttp;

import org.json.JSONArray;
import org.json.JSONObject;

import java.io.IOException;
import java.net.URI;
import java.net.URLEncoder;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Map;

public class JianpianModern extends Spider {
    private static final Map<String, String> HEADERS = new HashMap<>();
    static {
        HEADERS.put("User-Agent", "Mozilla/5.0 (Linux; Android 7.1.2; V2049A Build/UP1A.231005.007; wv) AppleWebKit/537.36 (KHTML, like Gecko) Version/4.0 Chrome/81.0.4044.117 Mobile Safari/537.36;webank/h5face;webank/1.0;netType:NETWORK_WIFI;appVersion:422;packageName:com.jp3.xg3");
    }

    private final List<String> sites = new ArrayList<>();
    private volatile String selectedSite = "";

    @Override
    public void init(Context context, String ext) {
        sites.clear();
        selectedSite = "";
        if (ext == null || ext.isBlank()) return;
        JSONObject config = new JSONObject(ext);
        Object value = config.opt("site");
        if (value instanceof JSONArray array) {
            for (int i = 0; i < array.length(); i++) addSite(array.optString(i));
        } else if (value != null) {
            addSite(value.toString());
        }
    }

    private void addSite(String value) {
        if (value == null) return;
        String site = value.trim().replaceAll("/+$", "");
        try {
            URI uri = URI.create(site);
            if ((uri.getScheme().equals("http") || uri.getScheme().equals("https")) && uri.getHost() != null && uri.getUserInfo() == null && !sites.contains(site))
                sites.add(site);
        } catch (Exception ignored) {
        }
    }

    private JSONObject get(String path) throws Exception {
        LinkedHashSet<String> candidates = new LinkedHashSet<>();
        if (!selectedSite.isEmpty()) candidates.add(selectedSite);
        candidates.addAll(sites);
        Exception failure = null;
        for (String site : candidates) {
            try {
                String body = OkHttp.string(site + path, HEADERS);
                if (body == null || body.isBlank()) throw new IOException("Empty Jianpian response");
                JSONObject result = new JSONObject(body);
                selectedSite = site;
                return result;
            } catch (Exception error) {
                failure = error;
            }
        }
        if (failure != null) throw failure;
        throw new IOException("No configured Jianpian endpoint");
    }

    private static String text(JSONObject object, String name) {
        Object value = object.opt(name);
        if (value == null || value == JSONObject.NULL) return "";
        if (value instanceof JSONArray array) {
            List<String> parts = new ArrayList<>();
            for (int i = 0; i < array.length(); i++) {
                Object entry = array.opt(i);
                String part = entry instanceof JSONObject child ? child.optString("name") : entry == null ? "" : entry.toString();
                if (!part.isBlank()) parts.add(part);
            }
            return String.join(",", parts);
        }
        return value.toString();
    }

    private static String image(String path) {
        if (path == null || path.isBlank()) return "";
        if (path.startsWith("//")) return "https:" + path;
        if (path.startsWith("/")) return "https://img.cqkgy.com" + path;
        return path;
    }

    private static Vod card(JSONObject item, String category) {
        JSONObject top = item.optJSONObject("top_category");
        if (category.equals("0") && top != null && !top.optString("id").isEmpty())
            category = top.optString("id");
        String title = text(item, "title");
        String id = text(item, "id");
        String picture = image(text(item, category.equals("67") ? "cover_image" : "path"));
        if (picture.isEmpty()) picture = image(text(item, "thumbnail"));
        if (id.isEmpty() || title.isEmpty()) return null;
        String key = id + "$$$" + title + "$$$" + picture + "$$$" + category;
        return new Vod(key, title, picture, text(item, "mask"));
    }

    private static List<Vod> cards(JSONObject response, String category) {
        List<Vod> result = new ArrayList<>();
        Object data = response.opt("data");
        if (data instanceof JSONObject object) {
            Object nested = object.opt("list");
            data = nested instanceof JSONArray ? nested : object.opt("dataList");
        }
        if (!(data instanceof JSONArray array)) return result;
        for (int i = 0; i < array.length(); i++) {
            if (!(array.opt(i) instanceof JSONObject item)) continue;
            if (item.opt("dataList") instanceof JSONArray children) {
                for (int j = 0; j < children.length(); j++) {
                    JSONObject child = children.optJSONObject(j);
                    if (child == null) continue;
                    Vod card = card(child, category);
                    if (card != null) result.add(card);
                }
            } else {
                Vod card = card(item, category);
                if (card != null) result.add(card);
            }
        }
        return result;
    }

    @Override
    public String homeContent(boolean filter) throws Exception {
        String[] names = {"电影", "电视剧", "动漫", "综艺", "短剧"};
        String[] ids = {"1", "2", "3", "4", "67"};
        List<Class> classes = new ArrayList<>();
        for (int i = 0; i < names.length; i++) classes.add(new Class(ids[i], names[i]));
        return Result.string(classes, cards(get("/api/dyTag/list?category_id=88"), "2"));
    }

    @Override
    public String homeVideoContent() throws Exception {
        return Result.string(cards(get("/api/dyTag/list?category_id=88"), "2"));
    }

    @Override
    public String categoryContent(String tid, String pg, boolean filter, HashMap<String, String> extend) throws Exception {
        Map<String, String> extra = extend == null ? Map.of() : extend;
        String path = tid.equals("67")
                ? "/api/crumb/shortList?fcate_pid=67&sort=update&page=" + pg + "&category_id=" + extra.getOrDefault("category_id", "")
                : "/api/crumb/list?fcate_pid=" + tid + "&category_id=" + extra.getOrDefault("category_id", "") +
                  "&area=" + extra.getOrDefault("area", "") + "&year=" + extra.getOrDefault("year", "") +
                  "&type=" + extra.getOrDefault("type", "") + "&sort=" + extra.getOrDefault("sort", "hot") + "&page=" + pg;
        List<Vod> list = cards(get(path), tid);
        return Result.get().vod(list).page(Integer.parseInt(pg), list.size() < 24 ? Integer.parseInt(pg) : Integer.MAX_VALUE, 24, list.size()).string();
    }

    @Override
    public String searchContent(String key, boolean quick, String pg) throws Exception {
        String path = "/api/v2/search/videoV2?key=" + URLEncoder.encode(key, StandardCharsets.UTF_8) + "&category_id=88&page=" + pg + "&pageSize=20";
        return Result.string(cards(get(path), "0"));
    }

    @Override
    public String detailContent(List<String> ids) throws Exception {
        String[] parts = ids.get(0).split("\\$\\$\\$", -1);
        if (parts.length < 4) throw new IOException("Invalid Jianpian item");
        boolean shortDrama = parts[3].equals("67");
        JSONObject data = get((shortDrama ? "/api/detail?vid=" : "/api/video/detailv2?id=") + URLEncoder.encode(parts[0], StandardCharsets.UTF_8)).optJSONObject("data");
        if (data == null) throw new IOException("Missing Jianpian detail");
        Vod vod = new Vod(ids.get(0), parts[1], image(parts[2]));
        vod.setVodContent(text(data, "description"));
        vod.setVodYear(text(data, "year"));
        vod.setVodArea(text(data, "area"));
        vod.setVodActor(text(data, "actors"));
        vod.setVodDirector(text(data, "directors"));
        List<String> names = new ArrayList<>();
        List<String> episodes = new ArrayList<>();
        if (shortDrama && data.opt("playlist") instanceof JSONArray playlist) {
            List<String> items = episodes(playlist);
            if (!items.isEmpty()) {
                names.add("常规线路");
                episodes.add(String.join("#", items));
            }
        } else if (data.opt("source_list_source") instanceof JSONArray groups) {
            for (int i = 0; i < groups.length(); i++) {
                if (!(groups.opt(i) instanceof JSONObject group)) continue;
                String name = text(group, "name");
                if (name.isEmpty()) continue;
                Object source = group.opt("source_list");
                List<String> items = source instanceof JSONArray array ? episodes(array) : source instanceof String string ? List.of(string.split("#")) : List.of();
                if (items.isEmpty()) continue;
                names.add(name);
                episodes.add(String.join("#", items));
            }
        }
        vod.setVodPlayFrom(String.join("$$$", names));
        vod.setVodPlayUrl(String.join("$$$", episodes));
        return Result.string(vod);
    }

    private static List<String> episodes(JSONArray array) {
        List<String> result = new ArrayList<>();
        for (int i = 0; i < array.length(); i++) {
            if (!(array.opt(i) instanceof JSONObject item)) continue;
            String url = text(item, "url");
            if (url.isEmpty()) continue;
            String title = text(item, "source_name");
            if (title.isEmpty()) title = text(item, "title");
            if (title.isEmpty()) title = String.valueOf(i + 1);
            if (url.startsWith("ftp")) url = "tvbox-xg:" + url;
            result.add(title + "$" + url);
        }
        return result;
    }

    @Override
    public String playerContent(String flag, String id, List<String> vipFlags) {
        if (!id.startsWith("http")) return Result.get().url(id).string();
        String lower = id.toLowerCase(java.util.Locale.ROOT);
        if (lower.contains(".m3u8") || lower.contains(".mpd") || lower.contains(".mp4") || lower.contains(".mkv") || lower.contains(".flv"))
            return Result.get().url(id).string();
        return Result.get().url(id).parse(1).jx().string();
    }
}
