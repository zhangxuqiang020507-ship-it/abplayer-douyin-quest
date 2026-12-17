package com.abplayer.xr;

import android.app.Activity;
import android.content.*;
import android.os.*;

/** Keep the current feed position while the catalog requests more pages. */
public final class DouyinVrBridge implements ServiceConnection {
    static final int START=1, STOP=2, RESULT=3;
    private static DouyinVrBridge active;
    private static final java.util.concurrent.atomic.AtomicReference<String> panel =
        new java.util.concurrent.atomic.AtomicReference<>("");
    private static final java.util.concurrent.atomic.AtomicInteger session =
        new java.util.concurrent.atomic.AtomicInteger();
    public static void openPanel(Activity owner,int section) {
        int id=session.incrementAndGet();
        panel.set("");
        ResultReceiver result=new ResultReceiver(new Handler(Looper.getMainLooper())) {
            @Override protected void onReceiveResult(int tab,Bundle data) {
                if (id!=session.get())return;
                String items=data==null?"":data.getString("items","");
                panel.set(tab>=0 && tab<3 && items.startsWith("[{") ? tab+items : "return");
            }
        };
        Intent intent=new Intent(owner,DouyinPanelActivity.class);
        intent.setAction(Intent.ACTION_MAIN).addCategory("com.oculus.intent.category.2D");
        intent.putExtra("section",DouyinRoutes.valid(section)).putExtra("catalogReceiver",result);
        owner.startActivity(intent);
    }
    public static String takePanelResult(){return panel.getAndSet("");}
    private final Context context;
    private final Handler ui=new Handler(Looper.getMainLooper());
    private final Messenger reply;
    private volatile int tab;
    private volatile String query;
    private volatile String initialSeen;
    private Messenger remote;
    private volatile String data="";
    private volatile boolean prewarmPending;
    private boolean bound;
    private volatile boolean closed;

    private DouyinVrBridge(Activity owner,int section,String key,String seen) {
        context=owner.getApplicationContext();
        tab=section;query=key;initialSeen=seen;
        reply=new Messenger(new Handler(Looper.getMainLooper(),m->{
            if(!closed && m.what==RESULT)data=m.getData().getString("items","error");
            return true;
        }));
    }
    public static void prewarm(Activity owner) {
        if (owner == null) return;
        DouyinVrBridge prior = active;
        if (prior != null && !prior.closed) return;
        browse(owner, 0, "", "");
        if (active != null) active.prewarmPending = true;
    }
    public static void browse(Activity owner,int section,String key,String seen){
        DouyinVrBridge prior=active;
        if(prior!=null && !prior.closed){
            if(prior.prewarmPending && prior.tab==section && prior.query.equals(key) && seen.isEmpty()
                    && (prior.data.isEmpty() || prior.data.startsWith("[{"))){
                prior.prewarmPending=false;
                return;
            }
            prior.prewarmPending=false;
            if(prior.remote!=null){
                prior.tab=section;
                prior.query=key;
                prior.initialSeen=seen;
                prior.data="";
                prior.ui.post(()->{if(!prior.closed)prior.request(seen);});
                return;
            }
        }
        close();
        DouyinVrBridge b=new DouyinVrBridge(owner,section,key,seen);
        active=b;
        try{
            b.bound=b.context.bindService(new Intent(owner,DouyinVrService.class),b,Context.BIND_AUTO_CREATE);
            if(!b.bound)b.data="bridge";
        }catch(RuntimeException e){b.data="bridge";}
    }
    public static String result(){return active==null?"error":active.data;}
    public static void close(){
        DouyinVrBridge b=active;
        active=null;
        if(b==null)return;
        b.closed=true;
        b.ui.post(()->{
            b.send(Message.obtain(null,STOP));
            if(b.bound)b.context.unbindService(b);
            b.remote=null;
        });
    }
    @Override public void onServiceConnected(ComponentName name,IBinder service){
        if(closed)return;
        remote=new Messenger(service);
        request(initialSeen);
    }
    private void request(String seen){
        if(remote==null){data="bridge";return;}
        Message m=Message.obtain(null,START,tab,0);
        m.getData().putString("query",query);
        m.getData().putString("seen",seen);
        send(m);
    }
    @Override public void onServiceDisconnected(ComponentName name){remote=null;data="error";}
    private void send(Message m){
        if(remote==null)return;
        m.replyTo=reply;
        try{remote.send(m);}catch(RemoteException e){data="error";}
    }
}
