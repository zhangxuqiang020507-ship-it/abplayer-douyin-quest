package com.abplayer.xr;

import android.annotation.SuppressLint;
import android.app.Activity;
import android.app.AlertDialog;
import android.content.Intent;
import android.graphics.Bitmap;
import android.graphics.Typeface;
import android.graphics.drawable.GradientDrawable;
import android.net.Uri;
import android.os.Bundle;
import android.view.Gravity;
import android.view.KeyEvent;
import android.view.View;
import android.view.ViewGroup;
import android.view.WindowManager;
import android.webkit.CookieManager;
import android.webkit.PermissionRequest;
import android.webkit.RenderProcessGoneDetail;
import android.webkit.WebChromeClient;
import android.webkit.WebResourceError;
import android.webkit.WebResourceRequest;
import android.webkit.WebResourceResponse;
import android.webkit.WebSettings;
import android.webkit.WebStorage;
import android.webkit.WebView;
import android.webkit.WebViewClient;
import android.widget.Button;
import android.widget.FrameLayout;
import android.widget.HorizontalScrollView;
import android.widget.LinearLayout;
import android.widget.ProgressBar;
import android.widget.TextView;
import android.widget.Toast;

/** 2D Douyin web login and fallback browser panel. Exports WebView cookies back to the native API client. */
public final class DouyinPanelActivity extends Activity {
    private static final int BG=0xff10121b, PAPER=0xff1e2130, INK=0xfff4f5fe, ACCENT=0xffff5577;
    private static final int FILL=ViewGroup.LayoutParams.MATCH_PARENT, AUTO=ViewGroup.LayoutParams.WRAP_CONTENT;
    private static final String ORIGINAL="com.abplayer.vr";
    private static final String PANEL_ONLY="net.xuqiangzhang.douyinpanel";
    private static boolean directoryReady;
    private final Button[] tabs=new Button[DouyinRoutes.LABELS.length];
    private WebView web;
    private final DouyinSite site=new DouyinSite();
    private LinearLayout bar;
    private FrameLayout frame;
    private ProgressBar progress;
    private TextView message;
    private View video;
    private LinearLayout fullscreenExit;
    private WebChromeClient.CustomViewCallback exitVideo;
    private int section;
    private boolean ready, failed, desktop;
    private android.os.ResultReceiver catalogReceiver;
    private boolean syncing;
    private boolean sessionCleared;
    private String lastPushedCookies = "";
    private String originalAgent;

    private int dp(int size) { return Math.round(size*getResources().getDisplayMetrics().density); }
    private void tip(String text) { Toast.makeText(this,text,Toast.LENGTH_SHORT).show(); }
    private void paint(Button button, boolean selected) {
        GradientDrawable bg=new GradientDrawable();
        bg.setCornerRadius(dp(13));
        bg.setColor(selected ? ACCENT : PAPER);
        button.setBackground(bg);
        button.setTextColor(selected ? 0xff180914 : INK);
        button.setTypeface(Typeface.DEFAULT,selected ? Typeface.BOLD : Typeface.NORMAL);
    }
    private Button action(LinearLayout row,String label,Runnable click) {
        Button b=new Button(this);
        b.setText(label);
        b.setAllCaps(false);
        b.setSingleLine(true);
        b.setTextSize(15);
        b.setMinWidth(0); b.setMinimumWidth(0);
        b.setPadding(dp(15),0,dp(15),0);
        b.setOnClickListener(v->click.run());
        b.setOnHoverListener((v,e)->{v.setAlpha(e.getActionMasked()==android.view.MotionEvent.ACTION_HOVER_EXIT ? 1f : .79f);return false;});
        paint(b,false);
        LinearLayout.LayoutParams layout=new LinearLayout.LayoutParams(AUTO,dp(46));
        layout.setMargins(dp(3),0,dp(3),0);
        row.addView(b,layout);
        return b;
    }
    private void highlight(int index) {
        for(int i=0;i<tabs.length;i++) {
            paint(tabs[i],index==i);
            tabs[i].setSelected(index==i);
        }
    }
    private void showPage(int index) {
        section=DouyinRoutes.valid(index);
        highlight(section);
        if(web==null) { startWeb(); return; }
        failed=false;
        message.setVisibility(View.GONE);
        web.setVisibility(View.VISIBLE);
        site.select(web,section,false);
        web.loadUrl(DouyinRoutes.URLS[section]);
    }
    private void openBrowser() {
        try {
            startActivity(new Intent(Intent.ACTION_VIEW,Uri.parse(DouyinRoutes.URLS[section]))
                .addCategory(Intent.CATEGORY_BROWSABLE));
        } catch(RuntimeException ex) {tip("系统没有可用的浏览器");}
    }
    private void leave() {
        if(PANEL_ONLY.equals(getPackageName())) {
            try {
                Intent launch=new Intent(Intent.ACTION_MAIN)
                    .setClassName(ORIGINAL,"com.abplayer.xr.AbPlayerActivity")
                    .addCategory(Intent.CATEGORY_LAUNCHER)
                    .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK|Intent.FLAG_ACTIVITY_RESET_TASK_IF_NEEDED);
                startActivity(launch);
            } catch(RuntimeException ex) { tip("请先安装 ABPlayer 正式版"); return; }
        }
        finish();
    }
    private String collectDouyinCookies() {
        try {
            CookieManager cm = CookieManager.getInstance();
            cm.flush();
            java.util.LinkedHashMap<String, String> jar = new java.util.LinkedHashMap<>();
            String[] origins = {
                "https://www.douyin.com",
                "https://live.douyin.com",
                "https://sso.douyin.com"
            };
            for (String origin : origins) {
                String raw = cm.getCookie(origin);
                if (raw == null || raw.isEmpty()) continue;
                for (String part : raw.split(";")) {
                    String trimmed = part.trim();
                    int eq = trimmed.indexOf('=');
                    if (eq <= 0) continue;
                    String k = trimmed.substring(0, eq).trim();
                    String v = trimmed.substring(eq + 1).trim();
                    if (!k.isEmpty() && !v.isEmpty()) jar.put(k, v);
                }
            }
            if (jar.isEmpty()) return "";
            StringBuilder sb = new StringBuilder();
            for (java.util.Map.Entry<String, String> e : jar.entrySet()) {
                if (sb.length() > 0) sb.append("; ");
                sb.append(e.getKey()).append('=').append(e.getValue());
            }
            return sb.toString();
        } catch (Throwable ignored) {
            return "";
        }
    }
    private boolean hasAuthCookie(String cookies) {
        if (cookies == null || cookies.isEmpty()) return false;
        for (String part : cookies.split(";")) {
            int eq = part.indexOf('=');
            if (eq <= 0) continue;
            String name = part.substring(0, eq).trim().toLowerCase(java.util.Locale.ROOT);
            if ("sessionid".equals(name) || "sessionid_ss".equals(name)
                    || "sid_tt".equals(name) || "uid_tt".equals(name)) {
                return true;
            }
        }
        return false;
    }
    private void pushCookieSnapshot() {
        if (catalogReceiver == null) return;
        String cookies = collectDouyinCookies();
        if (hasAuthCookie(cookies)) sessionCleared = false;
        String token = sessionCleared ? "__CLEARED__" : cookies;
        if (token.isEmpty() || token.equals(lastPushedCookies)) return;
        lastPushedCookies = token;
        Bundle result = new Bundle();
        result.putBoolean("cookiesOnly", true);
        result.putBoolean("cleared", sessionCleared);
        result.putString("cookies", sessionCleared ? "" : cookies);
        catalogReceiver.send(-1, result);
    }
    private void sendCatalog(int tab,String rows) {
        if(catalogReceiver==null)return;
        String cookies = collectDouyinCookies();
        if (hasAuthCookie(cookies)) sessionCleared = false;
        Bundle result=new Bundle();
        result.putString("items",rows);
        result.putBoolean("cleared", sessionCleared);
        result.putString("cookies", sessionCleared ? "" : cookies);
        catalogReceiver.send(tab,result);
        catalogReceiver=null;
    }
    private void syncCatalog() {
        if(web==null || failed || syncing)return;
        String cookies = collectDouyinCookies();
        if (hasAuthCookie(cookies)) {
            sessionCleared = false;
            if (section > 2) {
                sendCatalog(-1, "");
                finish();
                return;
            }
        }
        if(section>2){tip("请先完成扫码登录，或切到推荐/关注/收藏后再同步");return;}
        final int tab=section;
        final WebView current=web;
        syncing=true;
        current.evaluateJavascript(DouyinSite.listScript(tab),rows->{
            syncing=false;
            if(web!=current || section!=tab || isFinishing() || isDestroyed())return;
            if(!DouyinSite.hasRows(rows)){
                if (hasAuthCookie(collectDouyinCookies())) {
                    sendCatalog(-1, "");
                    finish();
                    return;
                }
                tip(DouyinSite.problem(rows).equals("route")?"当前页面与栏目不符，请重新选择栏目":"未发现登录态或视频，请先登录或等作品出现后重试");
                return;
            }
            CookieManager.getInstance().flush();
            sendCatalog(tab,rows);
            finish();
        });
    }
    private void changeVideo(int code) {
        if(web==null || failed) {tip("请先打开视频"); return;}
        web.requestFocus();
        web.dispatchKeyEvent(new KeyEvent(KeyEvent.ACTION_DOWN,code));
        web.dispatchKeyEvent(new KeyEvent(KeyEvent.ACTION_UP,code));
    }
    private void resetSession() {
        if(web==null) return;
        new AlertDialog.Builder(this).setTitle("清除抖音窗口的登录状态？")
            .setMessage("将清除此窗口的网页数据。手机、系统浏览器和 B 站登录不受影响。")
            .setNegativeButton("取消",null).setPositiveButton("清除",(d,which)->{
                sessionCleared=true;
                destroyWeb();
                WebStorage.getInstance().deleteAllData();
                CookieManager.getInstance().removeAllCookies(done->{
                    CookieManager.getInstance().flush();
                    pushCookieSnapshot();
                    if(!isFinishing() && !isDestroyed()) {section=0;startWeb();}
                });
            }).show();
    }
    private void options() {
        String[] items={"刷新当前页","在系统浏览器打开此栏目",desktop?"切换到移动网页":"切换到桌面网页",
            "清除此窗口登录状态","关闭窗口"};
        new AlertDialog.Builder(this).setTitle("抖音网页版").setItems(items,(d,i)->{
            if(i==0) {
                if(web==null || failed) showPage(section);
                else web.reload();
            } else if(i==1) openBrowser();
            else if(i==2) {
                desktop=!desktop;
                getSharedPreferences("douyin_panel",MODE_PRIVATE).edit().putBoolean("desktop",desktop).apply();
                if(web!=null) configurePage();
                showPage(section);
            } else if(i==3) resetSession();
            else finish();
        }).show();
    }
    @Override public void onCreate(Bundle state) {
        super.onCreate(state);
        if(!PANEL_ONLY.equals(getPackageName()))
            catalogReceiver=getIntent().getParcelableExtra("catalogReceiver");
        section=DouyinRoutes.valid(state!=null ? state.getInt("section") : getIntent().getIntExtra("section",0));
        desktop=getSharedPreferences("douyin_panel",MODE_PRIVATE).getBoolean("desktop",true);
        getWindow().addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON);
        getWindow().setStatusBarColor(BG); getWindow().setNavigationBarColor(BG);
        LinearLayout root=new LinearLayout(this);
        root.setOrientation(LinearLayout.VERTICAL); root.setBackgroundColor(BG);
        setContentView(root);
        bar=new LinearLayout(this);
        bar.setGravity(Gravity.CENTER_VERTICAL); bar.setPadding(dp(7),dp(7),dp(7),dp(7));
        root.addView(bar,new LinearLayout.LayoutParams(FILL,AUTO));
        action(bar,PANEL_ONLY.equals(getPackageName())?"ABPlayer":"返回",this::leave);
        if(catalogReceiver!=null)action(bar,"完成登录 / 同步",this::syncCatalog);
        HorizontalScrollView scroll=new HorizontalScrollView(this);
        bar.addView(scroll,new LinearLayout.LayoutParams(0,AUTO,1));
        LinearLayout row=new LinearLayout(this); row.setGravity(Gravity.CENTER_VERTICAL);
        scroll.addView(row,new FrameLayout.LayoutParams(AUTO,AUTO));
        for(int i=0;i<tabs.length;i++) {
            final int index=i;
            tabs[i]=action(row,DouyinRoutes.LABELS[i],()->showPage(index));
        }
        action(row,"上一条",()->changeVideo(KeyEvent.KEYCODE_DPAD_UP));
        action(row,"下一条",()->changeVideo(KeyEvent.KEYCODE_DPAD_DOWN));
        action(bar,"更多",this::options);
        progress=new ProgressBar(this,null,android.R.attr.progressBarStyleHorizontal);
        progress.setProgressTintList(android.content.res.ColorStateList.valueOf(ACCENT));
        root.addView(progress,new LinearLayout.LayoutParams(FILL,dp(3)));
        frame=new FrameLayout(this);
        root.addView(frame,new LinearLayout.LayoutParams(FILL,0,1));
        message=new TextView(this);
        message.setTextSize(18); message.setTextColor(INK); message.setGravity(Gravity.CENTER);
        message.setPadding(dp(30),dp(12),dp(30),dp(12));
        message.setVisibility(View.GONE);
        message.setOnClickListener(v->showPage(section));
        frame.addView(message,new FrameLayout.LayoutParams(FILL,FILL));
        highlight(section);
        startWeb();
    }
    private void error(String label) {
        failed=true;
        progress.setVisibility(View.INVISIBLE);
        if(web!=null) web.setVisibility(View.INVISIBLE);
        message.setText(label+"\n\n点这里重试，或在「更多」中使用系统浏览器");
        message.setVisibility(View.VISIBLE);
    }
    static void prepareWebProfile() {
        if(!directoryReady) {
            WebView.setDataDirectorySuffix("douyin");
            directoryReady=true;
        }
    }
    static String desktopAgent(String originalAgent) {
        return originalAgent.replaceFirst("\\(Linux;[^)]*\\)","(X11; Linux x86_64)")
            .replace(" Mobile Safari/"," Safari/").replace("Version/4.0 ","");
    }
    private void configurePage() {
        WebSettings s=web.getSettings();
        s.setUseWideViewPort(true); s.setLoadWithOverviewMode(true);
        s.setSupportZoom(true); s.setBuiltInZoomControls(true); s.setDisplayZoomControls(false);
        s.setUserAgentString(desktop ? desktopAgent(originalAgent) : originalAgent);
    }
    @SuppressLint("SetJavaScriptEnabled")
    private void startWeb() {
        if(web!=null || isFinishing() || isDestroyed()) return;
        try {
            prepareWebProfile();
            web=new WebView(this);
            web.setBackgroundColor(BG);
            WebSettings s=web.getSettings();
            originalAgent=s.getUserAgentString();
            s.setJavaScriptEnabled(true); s.setDomStorageEnabled(true);
            s.setAllowContentAccess(false); s.setAllowFileAccess(false);
            s.setMixedContentMode(WebSettings.MIXED_CONTENT_NEVER_ALLOW);
            s.setMediaPlaybackRequiresUserGesture(false);
            s.setJavaScriptCanOpenWindowsAutomatically(false);
            s.setSupportMultipleWindows(false);
            CookieManager.getInstance().setAcceptCookie(true);
            CookieManager.getInstance().setAcceptThirdPartyCookies(web,false);
            configurePage();
            web.setWebViewClient(new WebViewClient(){
                @Override public boolean shouldOverrideUrlLoading(WebView v,WebResourceRequest req) {
                    if(!req.isForMainFrame()) return false;
                    if(DouyinRoutes.allowed(req.getUrl().toString())) return false;
                    if(req.hasGesture()) tip("当前窗口只打开抖音官网");
                    return true;
                }
                @Override public void onPageStarted(WebView v,String url,Bitmap favicon) {
                    if(v!=web) return;
                    if(!DouyinRoutes.allowed(url)) {v.stopLoading();error("此页面不属于抖音官网");return;}
                    failed=false; progress.setVisibility(View.VISIBLE);
                }
                @Override public void doUpdateVisitedHistory(WebView v,String url,boolean reload) {
                    if(v!=web) return;
                    site.visible();
                    pushCookieSnapshot();
                    int next=DouyinRoutes.section(url);
                    if(next>=0) { section=next; highlight(next); }
                }
                @Override public void onPageFinished(WebView v,String url) {
                    if(v!=web) return;
                    pushCookieSnapshot();
                }
                @Override public void onReceivedError(WebView v,WebResourceRequest r,WebResourceError e) {
                    if(v==web && r.isForMainFrame()) error("网页未能加载，请检查网络");
                }
                @Override public void onReceivedHttpError(WebView v,WebResourceRequest r,WebResourceResponse reply) {
                    if(v==web && r.isForMainFrame() && reply.getStatusCode()>=500) error("抖音服务暂时不可用");
                }
                @Override public boolean onRenderProcessGone(WebView v,RenderProcessGoneDetail why) {
                    if(v==web) {destroyWeb();error("网页进程已退出");}
                    return true;
                }
            });
            web.setWebChromeClient(new WebChromeClient(){
                @Override public void onProgressChanged(WebView v,int p) {
                    if(web!=v) return;
                    progress.setProgress(p);
                    progress.setVisibility(p>=100 || failed ? View.INVISIBLE : View.VISIBLE);
                }
                @Override public void onPermissionRequest(PermissionRequest req) {req.deny();}
                @Override public void onShowCustomView(View view,CustomViewCallback callback) {
                    if(video!=null) { callback.onCustomViewHidden(); return; }
                    video=view; exitVideo=callback; bar.setVisibility(View.GONE);
                    frame.addView(view,new FrameLayout.LayoutParams(FILL,FILL));
                    fullscreenExit=new LinearLayout(DouyinPanelActivity.this);
                    fullscreenExit.setPadding(dp(8),dp(8),dp(8),dp(8));
                    action(fullscreenExit,"退出全屏",DouyinPanelActivity.this::endVideo);
                    frame.addView(fullscreenExit,new FrameLayout.LayoutParams(AUTO,AUTO,Gravity.TOP|Gravity.END));
                }
                @Override public void onHideCustomView() {endVideo();}
            });
            frame.addView(web,0,new FrameLayout.LayoutParams(FILL,FILL));
            ready=true;
            showPage(section);
        } catch(RuntimeException | LinkageError ex) {destroyWeb();error("系统 WebView 无法启动");}
    }
    private void endVideo() {
        if(video==null) return;
        frame.removeView(fullscreenExit); fullscreenExit=null;
        frame.removeView(video); video=null;
        bar.setVisibility(View.VISIBLE);
        WebChromeClient.CustomViewCallback cb=exitVideo;
        exitVideo=null;
        if(cb!=null) cb.onCustomViewHidden();
    }
    private void destroyWeb() {
        site.stop();
        endVideo();
        if(web==null) return;
        WebView old=web; web=null; ready=false;
        frame.removeView(old); old.destroy();
    }
    @Override protected void onSaveInstanceState(Bundle state) {
        state.putInt("section",section); super.onSaveInstanceState(state);
    }
    @Override public void onBackPressed() {
        if(video!=null) endVideo();
        else if(!failed && web!=null && web.canGoBack()) web.goBack();
        else finish();
    }
    @Override protected void onPause() {
        if(ready) {web.onPause(); CookieManager.getInstance().flush(); pushCookieSnapshot();}
        super.onPause();
    }
    @Override protected void onResume() {
        super.onResume();
        if(ready) web.onResume();
    }
    @Override public void finish(){
        if(ready)CookieManager.getInstance().flush();
        sendCatalog(-1,"");
        super.finish();
    }
    @Override protected void onDestroy() {
        if(!isChangingConfigurations())sendCatalog(-1,"");
        destroyWeb();super.onDestroy();
    }
}
