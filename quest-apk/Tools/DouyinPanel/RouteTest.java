package com.abplayer.xr;
public final class RouteTest {
    public static void main(String[] args) {
        if(!DouyinRoutes.featured("https://www.douyin.com/jingxuan?from_nav=1") ||
           DouyinRoutes.featured("https://www.douyin.com/follow") ||
           DouyinRoutes.featured("https://www.douyin.com/user/self?showTab=favorite_collection") ||
           DouyinRoutes.featured("https://www.douyin.com.invalid/jingxuan")) throw new AssertionError("featured");
        if(DouyinRoutes.URLS.length != 4 || DouyinRoutes.LABELS.length != 4) throw new AssertionError();
        for(int i=0;i<4;i++) {
            if(DouyinRoutes.valid(i)!=i || DouyinRoutes.section(DouyinRoutes.URLS[i])!=i) throw new AssertionError(i);
        }
        for(String s:new String[]{null,"","https://www.douyin.com.other.invalid","file:///sdcard/video.mp4",
            "javascript:alert(1)","intent://douyin.com","https://test@www.douyin.com","http://www.douyin.com",
            "https://www.douyin.com:444","https://notdouyin.com","https://bad host","data:text/plain,xx"}) {
            if(DouyinRoutes.allowed(s)) throw new AssertionError(s);
        }
        if(!DouyinRoutes.allowed("https://www.douyin.com:443/video/123") ||
           DouyinRoutes.valid(-1)!=0 || DouyinRoutes.valid(4)!=0 ||
           DouyinRoutes.section("https://www.douyin.com/user/self?from_nav=1&showTab=favorite_collection")!=2)
            throw new AssertionError();
        System.out.println("OK: 4 routes, URL policy, query ordering, invalid index fallback");
    }
}
