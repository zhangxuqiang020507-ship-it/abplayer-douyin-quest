package com.abplayer.xr;

import android.annotation.SuppressLint;
import android.app.Service;
import android.app.Presentation;
import android.hardware.display.DisplayManager;
import android.hardware.display.VirtualDisplay;
import android.media.ImageReader;
import android.graphics.PixelFormat;
import android.content.Intent;
import android.net.Uri;
import android.os.*;
import android.view.View;
import android.view.KeyEvent;
import android.view.InputDevice;
import android.view.MotionEvent;
import android.webkit.*;
import org.json.JSONArray;
import org.json.JSONObject;
import java.io.ByteArrayInputStream;
import java.util.HashMap;
import java.util.HashSet;
import java.util.LinkedHashMap;
import java.util.Locale;
import static com.abplayer.xr.DouyinVrBridge.*;

/** Read the site's visible cards, keeping the same page for subsequent batches. */
public final class DouyinVrService extends Service {
    private String reason="loading";
    private ImageReader surface;
    private VirtualDisplay display;
    private Presentation window;
    private WebView web;
    private Messenger client;
    private int tab,attempts;
    private int serial, limit, idlePolls, payload, newInBatch;
    private long startedAtMs;
    private boolean append;
    private final HashSet<String> seen=new HashSet<>();
    private final HashMap<String,JSONObject> known=new HashMap<>();
    private LinkedHashMap<String,JSONObject> batch;
    private final Runnable expire=this::release;
    private final Handler ui=new Handler(Looper.getMainLooper());
    private final Runnable poll=this::collect;
    private final DouyinSite site=new DouyinSite();

    @Override public IBinder onBind(Intent intent){
        return new Messenger(new Handler(Looper.getMainLooper(),m->{
            if(m.what==STOP && m.replyTo.equals(client))release();
            if(m.what==START){
                String prior=m.getData().getString("seen","");
                append=!prior.isEmpty();
                boolean resume=append && web!=null && m.replyTo.equals(client) && m.arg1==tab;
                boolean reuseView=!resume && web!=null;
                if(!resume && !reuseView)release();
                else if(reuseView){
                    ui.removeCallbacks(poll);site.stop();seen.clear();known.clear();newInBatch=0;
                }
                ui.removeCallbacks(expire);
                client=m.replyTo;tab=m.arg1;attempts=idlePolls=payload=newInBatch=0;reason="loading";
                startedAtMs=SystemClock.uptimeMillis();
                batch=new LinkedHashMap<>();limit=tab==4?16:(append?6:4);serial++;
                if(append){
                    for(String priorId:prior.split(",")){
                        if(validItemId(priorId)){
                            seen.add(priorId);
                            if(!known.containsKey(priorId)){
                                JSONObject stub=new JSONObject();
                                try{stub.put("id",priorId);stub.put("title","");stub.put("author","");stub.put("cover","");stub.put("avatar","");}
                                catch(org.json.JSONException ignored){}
                                known.put(priorId,stub);
                            }
                        }
                    }
                }
                try{
                    if(resume){
                        web.onResume();
                        if(window!=null)window.show();
                        ui.postDelayed(poll,120);
                    }else start(m.getData().getString("query",""), reuseView);
                }
                catch(RuntimeException | LinkageError e){finishQuery("error");}
            }
            return true;
        })).getBinder();
    }
    @Override public boolean onUnbind(Intent intent){release();return false;}
    @Override public void onDestroy(){release();super.onDestroy();}
    // A detached WebView can stay hidden and never lay out lazy feed cards.
    // Render just this app's page on a private display for the duration of a query.
    private void createView(){
        try{
            surface=ImageReader.newInstance(960,640,PixelFormat.RGBA_8888,2);
            surface.setOnImageAvailableListener(reader->{
                if(surface!=reader)return;
                android.media.Image frame=reader.acquireLatestImage();
                if(frame!=null)frame.close();
            },ui);
            display=getSystemService(DisplayManager.class).createVirtualDisplay("ABPlayer catalog",
                960,640,160,surface.getSurface(),DisplayManager.VIRTUAL_DISPLAY_FLAG_OWN_CONTENT_ONLY |
                DisplayManager.VIRTUAL_DISPLAY_FLAG_PRESENTATION);
            if(display!=null){
                window=new Presentation(this,display.getDisplay());
                web=new WebView(window.getContext());
                window.setContentView(web);
                window.show();
                return;
            }
        }catch(RuntimeException ignored){}
        disposeView();
        web=new WebView(this);
        int exact=View.MeasureSpec.EXACTLY;
        web.measure(View.MeasureSpec.makeMeasureSpec(960,exact),View.MeasureSpec.makeMeasureSpec(640,exact));
        web.layout(0,0,960,640);
    }
    private void disposeView(){
        WebView old=web;web=null;
        if(window!=null){window.dismiss();window=null;}
        if(old!=null){
            if(old.getParent() instanceof android.view.ViewGroup)
                ((android.view.ViewGroup)old.getParent()).removeView(old);
            old.destroy();
        }
        if(display!=null){display.release();display=null;}
        if(surface!=null){surface.setOnImageAvailableListener(null,null);surface.close();surface=null;}
    }
    private static boolean shouldBlockHeavyResource(Uri uri){
        if(uri==null)return false;
        String host=uri.getHost();
        if(host==null)return false;
        host=host.toLowerCase(Locale.ROOT);
        if(host.endsWith(".douyinvod.com") || host.endsWith(".douyincdn.com")
                || host.endsWith(".bytefcdnrd.com") || host.equals("mcs.snssdk.com")
                || host.equals("mon.zijieapi.com") || host.endsWith(".snssdk.com") && uri.getPath()!=null && uri.getPath().startsWith("/aweme/v1/play"))
            return true;
        String path=uri.getPath();
        if(path!=null){
            String p=path.toLowerCase(Locale.ROOT);
            if(p.endsWith(".mp4") || p.endsWith(".m4s") || p.endsWith(".flv") || p.endsWith(".m3u8")
                    || p.endsWith(".ts") || p.endsWith(".mp3") || p.endsWith(".aac")
                    || p.endsWith(".woff2") || p.endsWith(".woff") || p.endsWith(".ttf"))
                return true;
        }
        return false;
    }
    @SuppressLint("SetJavaScriptEnabled")
    private void start(String query, boolean reuseView) {
        if(!reuseView){
            DouyinPanelActivity.prepareWebProfile();
            createView();
            WebSettings s=web.getSettings();
            s.setJavaScriptEnabled(true);s.setDomStorageEnabled(true);
            s.setUseWideViewPort(true);s.setLoadWithOverviewMode(true);
            s.setMediaPlaybackRequiresUserGesture(true);
            s.setBlockNetworkImage(true);
            s.setAllowFileAccess(false);s.setAllowContentAccess(false);
            s.setMixedContentMode(WebSettings.MIXED_CONTENT_NEVER_ALLOW);
            s.setCacheMode(WebSettings.LOAD_DEFAULT);
            if(getSharedPreferences("douyin_panel",MODE_PRIVATE).getBoolean("desktop",true))
                s.setUserAgentString(DouyinPanelActivity.desktopAgent(s.getUserAgentString()));
            CookieManager.getInstance().setAcceptCookie(true);
            CookieManager.getInstance().setAcceptThirdPartyCookies(web,false);
            web.setWebChromeClient(new WebChromeClient(){
                @Override public void onPermissionRequest(PermissionRequest request){request.deny();}
            });
            web.setWebViewClient(new WebViewClient(){
                @Override public WebResourceResponse shouldInterceptRequest(WebView v,WebResourceRequest r){
                    if(!r.isForMainFrame() && shouldBlockHeavyResource(r.getUrl())){
                        return new WebResourceResponse("text/plain","utf-8",204,"No Content",null,new ByteArrayInputStream(new byte[0]));
                    }
                    return null;
                }
                @Override public boolean shouldOverrideUrlLoading(WebView v,WebResourceRequest r){
                    return r.isForMainFrame()&&!DouyinRoutes.allowed(r.getUrl().toString());
                }
                @Override public void onPageFinished(WebView v,String url){if(v==web)site.visible();}
                @Override public void onReceivedError(WebView v,WebResourceRequest r,WebResourceError e){
                    if(v==web&&r.isForMainFrame())ui.post(()->{if(v==web)finishQuery("network");});
                }
                @Override public void onReceivedHttpError(WebView v,WebResourceRequest r,WebResourceResponse e){
                    if(v==web && r.isForMainFrame() && e.getStatusCode()>=400)
                        ui.post(()->{if(v==web)finishQuery("http"+e.getStatusCode());});
                }
                @Override public boolean onRenderProcessGone(WebView v,RenderProcessGoneDetail detail){
                    if(v==web)finishQuery("error");return true;
                }
            });
        }else{
            web.onResume();
            if(window!=null)window.show();
            web.stopLoading();
        }
        site.select(web,tab,false);
        web.loadUrl(tab==3?"https://www.douyin.com/search/"+Uri.encode(query)+"?type=video":DouyinRoutes.URLS[DouyinRoutes.valid(tab)]);
        ui.postDelayed(poll,350);
    }
    private void collect(){
        final WebView current=web;
        final int ticket=serial;
        if(current==null || batch==null)return;
        if(++attempts>45){complete();return;}
        if(!DouyinRoutes.allowed(current.getUrl())){ui.postDelayed(poll,380);return;}
        current.evaluateJavascript(DouyinSite.backgroundScript(tab),items->{
            if(current!=web || ticket!=serial || batch==null)return;
            if(!DouyinSite.hasRows(items)){
                reason=DouyinSite.problem(items);
                if(batch.size()>0 && ++idlePolls>=3){complete();return;}
                ui.postDelayed(poll,380);
                return;
            }
            int beforeNew=newInBatch;
            boolean enriched=false;
            try{
                JSONArray rows=new JSONArray(items);
                for(int i=0;i<rows.length();i++){
                    JSONObject row=rows.getJSONObject(i);
                    String id=row.optString("id");
                    if(!validItemId(id))continue;
                    JSONObject existing=known.get(id);
                    if(existing!=null){
                        if(mergeFields(existing,row)){
                            enriched=true;
                            if(!batch.containsKey(id)){
                                int size=existing.toString().length()+1;
                                if(payload+size<=93000){batch.put(id,existing);payload+=size;}
                            }
                        }
                        continue;
                    }
                    if(seen.contains(id))continue;
                    JSONObject entry=new JSONObject();
                    entry.put("id",id);
                    entry.put("title",row.optString("title",""));
                    entry.put("author",row.optString("author",""));
                    entry.put("cover",row.optString("cover",""));
                    entry.put("avatar",row.optString("avatar",""));
                    int size=entry.toString().length()+1;
                    if(payload+size>93000){complete();return;}
                    seen.add(id);known.put(id,entry);batch.put(id,entry);payload+=size;newInBatch++;
                }
            }catch(org.json.JSONException ex){reason="script";complete();return;}
            reason="stalled";
            idlePolls=(newInBatch==beforeNew && !enriched)?idlePolls+1:0;
            if(newInBatch>=limit || idlePolls>=6 || (!append && batch.size()>0 && attempts>=8)){
                complete();return;
            }
            if(append || batch.size()>0)advance(current);
            ui.postDelayed(poll,380);
        });
    }
    private static boolean validItemId(String id){
        return id!=null && (id.matches("[0-9]{17,20}") || id.matches("live:[0-9]{6,15}"));
    }
    private static boolean mergeFields(JSONObject target,JSONObject incoming){
        boolean changed=false;
        for(String key:new String[]{"title","author","cover","avatar"}){
            String next=incoming.optString(key,"").trim();
            String cur=target.optString(key,"").trim();
            if(!next.isEmpty() && cur.isEmpty()){
                try{target.put(key,next);changed=true;}
                catch(org.json.JSONException ignored){}
            }
        }
        return changed;
    }
    private void advance(WebView current){
        // Prefer mouse wheel scrolling across all sections; alternate DPAD_DOWN on vertical feeds when stalled.
        if((tab==0 || tab==1) && idlePolls%2==1){
            current.requestFocus();
            current.dispatchKeyEvent(new KeyEvent(KeyEvent.ACTION_DOWN,KeyEvent.KEYCODE_DPAD_DOWN));
            current.dispatchKeyEvent(new KeyEvent(KeyEvent.ACTION_UP,KeyEvent.KEYCODE_DPAD_DOWN));
        }else{
            MotionEvent.PointerProperties pointer=new MotionEvent.PointerProperties();
            pointer.id=0;pointer.toolType=MotionEvent.TOOL_TYPE_MOUSE;
            MotionEvent.PointerCoords coords=new MotionEvent.PointerCoords();
            coords.x=current.getWidth()*.52f;coords.y=current.getHeight()*.55f;
            coords.setAxisValue(MotionEvent.AXIS_VSCROLL,-6f);
            long t=SystemClock.uptimeMillis();
            MotionEvent wheel=MotionEvent.obtain(t,t,MotionEvent.ACTION_SCROLL,1,
                new MotionEvent.PointerProperties[]{pointer},new MotionEvent.PointerCoords[]{coords},
                0,0,1,1,0,0,InputDevice.SOURCE_MOUSE,0);
            try{current.dispatchGenericMotionEvent(wheel);}finally{wheel.recycle();}
        }
    }
    private void complete(){
        if(batch==null)return;
        if(batch.isEmpty()){finishQuery(reason);return;}
        JSONArray out=new JSONArray();
        for(JSONObject row:batch.values())out.put(row);
        finishQuery(out.toString());
    }
    private void finishQuery(String items){
        if(batch==null)return;
        boolean success=DouyinSite.hasRows(items);
        int count=batch.size();
        batch=null;
        if(client!=null){
            long elapsedMs=startedAtMs>0?SystemClock.uptimeMillis()-startedAtMs:0;
            android.util.Log.i("ABDouyin","section="+tab+" view="+(window!=null?"attached":"detached")+
                " result="+(success?"cards":items)+" polls="+attempts+" ms="+elapsedMs+
                " append="+append+" added="+count+" seen="+seen.size());
            Message m=Message.obtain(null,RESULT);m.getData().putString("items",items);
            try{client.send(m);}catch(RemoteException ignored){}
        }
        if(success && web!=null){
            site.stop();
            web.evaluateJavascript("document.querySelectorAll('video,audio').forEach(v=>{v.muted=true;v.pause()})",null);
            web.onPause();
            if(window!=null)window.hide();
            ui.postDelayed(expire,240000);
        }else release();
    }
    private void release(){
        serial++;batch=null;seen.clear();known.clear();newInBatch=0;
        ui.removeCallbacks(expire);ui.removeCallbacks(poll);site.stop();client=null;
        disposeView();
    }
}
