package com.abplayer.xr;

import java.net.URI;
import java.util.Locale;

final class DouyinRoutes {
    static final String[] LABELS = {"推荐", "关注", "收藏", "我的 / 登录", "直播"};
    static final String[] URLS = {
        "https://www.douyin.com/?recommend=1&from_nav=1",
        "https://www.douyin.com/follow?from_nav=1",
        "https://www.douyin.com/user/self?showTab=favorite_collection",
        "https://www.douyin.com/user/self?from_nav=1",
        "https://live.douyin.com/"
    };

    static int valid(int i) { return i >= 0 && i < URLS.length ? i : 0; }

    static boolean allowed(String url) {
        if (url == null) return false;
        try {
            URI u = URI.create(url);
            if (!"https".equalsIgnoreCase(u.getScheme()) || u.getHost() == null ||
                u.getRawUserInfo() != null || (u.getPort() != -1 && u.getPort() != 443)) return false;
            String host = u.getHost().toLowerCase(Locale.ROOT);
            return host.equals("douyin.com") || host.endsWith(".douyin.com");
        } catch (IllegalArgumentException ex) { return false; }
    }

    static boolean featured(String url) {
        if (!allowed(url)) return false;
        URI uri = URI.create(url);
        return "www.douyin.com".equalsIgnoreCase(uri.getHost()) &&
            ("/jingxuan".equals(uri.getPath()) || "/jingxuan/".equals(uri.getPath()));
    }

    static int section(String url) {
        if (!allowed(url)) return -1;
        URI u = URI.create(url);
        String host = u.getHost() != null ? u.getHost().toLowerCase(Locale.ROOT) : "";
        if ("live.douyin.com".equals(host)) return 4;
        String path = u.getPath();
        if (path != null && (path.equals("/live") || path.startsWith("/live/"))) return 4;
        if ("/follow".equals(path)) return 1;
        if ("/user/self".equals(path)) {
            String q = u.getQuery();
            if (q != null) for (String p : q.split("&"))
                if (p.equals("showTab=favorite_collection")) return 2;
            return 3;
        }
        return "/".equals(path) || path.isEmpty() ? 0 : -1;
    }
}
