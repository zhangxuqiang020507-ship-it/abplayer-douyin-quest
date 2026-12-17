package net.xuqiangzhang.abduo;

import android.app.Activity;
import android.content.Intent;
import android.graphics.Typeface;
import android.graphics.drawable.GradientDrawable;
import android.os.Bundle;
import android.view.Gravity;
import android.view.View;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.TextView;
import android.widget.Toast;
import com.abplayer.xr.DouyinPanelActivity;

public final class DuoHomeActivity extends Activity {
    static final int BG=0xff0c111a, WHITE=0xfff4f8ff, MUTED=0xff9caec2;
    static final int CYAN=0xff79dcff, ROSE=0xffff869f;
    static final int MATCH=-1, WRAP=-2;
    private boolean opening;

    int dp(int n) {return Math.round(n*getResources().getDisplayMetrics().density);}
    LinearLayout layout(boolean vertical) {
        LinearLayout l=new LinearLayout(this);
        l.setOrientation(vertical?LinearLayout.VERTICAL:LinearLayout.HORIZONTAL);
        l.setGravity(Gravity.CENTER_VERTICAL);
        return l;
    }
    GradientDrawable surface(int from,int to,int edge,int radius) {
        GradientDrawable d=new GradientDrawable(GradientDrawable.Orientation.TL_BR,new int[]{from,to});
        d.setCornerRadius(dp(radius));d.setStroke(dp(1),edge);return d;
    }
    TextView label(String text,int size,int color,boolean bold) {
        TextView l=new TextView(this);
        l.setText(text);l.setTextSize(size);l.setTextColor(color);l.setIncludeFontPadding(false);
        if(bold)l.setTypeface(Typeface.DEFAULT_BOLD);
        return l;
    }
    void clickable(View v,Runnable action) {
        v.setFocusable(true);
        v.setOnClickListener(t->action.run());
        v.setOnHoverListener((t,e)->{t.setAlpha(e.getActionMasked()==android.view.MotionEvent.ACTION_HOVER_EXIT?1f:.8f);return false;});
        v.setOnFocusChangeListener((t,selected)->t.setElevation(selected?dp(8):0));
    }
    void open(int index) {
        if(opening)return;
        opening=true;
        try {
            if(index<0) {
                Intent i=new Intent(Intent.ACTION_MAIN)
                    .setClassName(getPackageName(),"com.abplayer.xr.AbPlayerActivity")
                    .addCategory("com.oculus.intent.category.VR")
                    .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK);
                startActivity(i);
                finishAndRemoveTask();
            } else {
                startActivity(new Intent(this,DouyinPanelActivity.class)
                    .setAction(Intent.ACTION_MAIN).addCategory("com.oculus.intent.category.2D")
                    .putExtra("section",index));
            }
        } catch(RuntimeException e) {
            opening=false;
            Toast.makeText(this,"无法启动，请在 Quest 主界面重试",Toast.LENGTH_LONG).show();
        }
    }
    View tile(boolean vr) {
        LinearLayout l=layout(true);
        int accent=vr?CYAN:ROSE;
        l.setBackground(surface(vr?0xff153853:0xff452438,vr?0xff122338:0xff271c2b,vr?0xff2b526e:0xff623449,24));
        l.setPadding(dp(24),dp(25),dp(24),dp(25));
        TextView kind=label(vr?"VR   /   沉浸影院":"WEB   /   抖音官网",14,accent,true);
        kind.setLetterSpacing(.07f);l.addView(kind);
        TextView title=label(vr?"B 站":"抖音",35,WHITE,true);
        title.setPadding(0,dp(20),0,dp(8));l.addView(title);
        l.addView(label(vr?"推荐 · 动态 · 本地片库":"推荐 · 关注 · 收藏",15,0xffd2dae5,false));
        TextView go=label(vr?"进入 ABPlayer    ›":"开始刷视频    ›",17,accent,true);
        go.setPadding(0,dp(32),0,0);l.addView(go);
        clickable(l,()->open(vr?-1:0));
        return l;
    }
    @Override protected void onResume(){super.onResume();opening=false;}
    @Override protected void onCreate(Bundle state){
        super.onCreate(state);
        getWindow().setStatusBarColor(BG);getWindow().setNavigationBarColor(BG);
        ScrollView scroller=new ScrollView(this);scroller.setFillViewport(true);scroller.setBackgroundColor(BG);
        LinearLayout root=layout(true);
        root.setGravity(Gravity.CENTER_VERTICAL); root.setPadding(dp(30),dp(26),dp(30),dp(26));
        scroller.addView(root,new ScrollView.LayoutParams(MATCH,WRAP));
        setContentView(scroller);
        TextView brand=label("AB Player   /   双源版",22,WHITE,true);
        brand.setPadding(0,0,0,dp(24));root.addView(brand);
        LinearLayout tiles=layout(false);root.addView(tiles,new LinearLayout.LayoutParams(MATCH,WRAP));
        for(int i=0;i<2;i++){
            LinearLayout.LayoutParams p=new LinearLayout.LayoutParams(0,WRAP,1);
            if(i==0)p.rightMargin=dp(9);else p.leftMargin=dp(9);
            tiles.addView(tile(i==0),p);
        }
        TextView jump=label("抖音快捷入口",15,MUTED,false);jump.setPadding(0,dp(25),0,dp(11));root.addView(jump);
        LinearLayout row=layout(false); root.addView(row,new LinearLayout.LayoutParams(MATCH,WRAP));
        String[] labels={"推荐","关注","收藏","我的 / 登录"};
        for(int i=0;i<labels.length;i++){
            final int tab=i;
            TextView link=label(labels[i],16,WHITE,true);link.setGravity(Gravity.CENTER);
            link.setBackground(surface(0xff1d2939,0xff1a2331,0xff2c394a,15));
            clickable(link,()->open(tab));
            LinearLayout.LayoutParams p=new LinearLayout.LayoutParams(0,dp(55),1);
            if(i>0)p.leftMargin=dp(9);row.addView(link,p);
        }
        TextView note=label("抖音窗口左上角可返回。退出影院后，重新打开双源版即可选台。",14,MUTED,false);
        note.setPadding(0,dp(21),0,0);root.addView(note);
    }
}
