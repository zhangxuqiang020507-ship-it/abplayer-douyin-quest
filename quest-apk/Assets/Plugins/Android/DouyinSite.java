package com.abplayer.xr;

import android.os.Handler;
import android.os.Looper;
import android.webkit.WebView;

/** Restrict navigation to the official site and operate its visible controls only.
 * Only displayed work metadata is passed back to the catalog. */
final class DouyinSite {
    // Query only the current official section. No storage, request or account data is read.
    private static final String LIST =
        "(tab=>{\n" +
        " const isLiveHost=location.origin==='https://live.douyin.com';\n" +
        " if(tab===4){\n" +
        "  if(!isLiveHost)return 'route';\n" +
        "  const visible=e=>e?.getClientRects().length;\n" +
        "  const clean=s=>String(s||'').replace(/\\s+/g,' ').trim();\n" +
        "  const bad=s=>!s||/^\\d{5,15}$/.test(s)||/^(直播|直播中|关注|已关注|登录|推荐|首页|热门|游戏|娱乐|知识|体育|全部|抖音直播|点击进入)$/.test(s);\n" +
        "  const rows=new Map();\n" +
        "  for(const a of document.querySelectorAll('a[href]')){\n" +
        "   if(!visible(a)||a.closest('aside,nav,[role=dialog]'))continue;\n" +
        "   let u;try{u=new URL(a.href,location.origin);}catch(e){continue;}\n" +
        "   if(u.origin!=='https://live.douyin.com')continue;\n" +
        "   const m=u.pathname.match(/^\\/(\\d{6,15})\\/?$/);\n" +
        "   if(!m)continue;\n" +
        "   const rid=m[1], key='live:'+rid;\n" +
        "   if(!rows.has(key)&&rows.size>=24)continue;\n" +
        "   const card=a.closest('li,article,[class*=\"card\"],[class*=\"Card\"],[class*=\"room\"],[class*=\"Room\"]')||a;\n" +
        "   const imgs=Array.from(card.querySelectorAll('img')||[]);\n" +
        "   const pic=imgs.find(i=>i&&(i.naturalWidth>=150||(typeof i.getBoundingClientRect==='function'&&i.getBoundingClientRect().width>=110)))||imgs[0];\n" +
        "   const av=imgs.find(i=>i&&i!==pic&&/^https:\\/\\//.test(i.currentSrc||i.src||''));\n" +
        "   const texts=Array.from(card.querySelectorAll('h1,h2,h3,h4,p,span,div')).map(n=>clean(n.innerText)).filter(t=>t&&t.length<=80&&!bad(t)&&!/^\\d+(?:\\.\\d+)?万?(?:人|观看|在线)?$/.test(t));\n" +
        "   const uniq=[...new Set(texts)];\n" +
        "   const title=uniq[0]||clean(pic?.alt)||'';\n" +
        "   const author=(uniq[1]||'').replace(/^@+/,'').trim();\n" +
        "   const cover=pic?.currentSrc||pic?.src||'';\n" +
        "   const avatar=av?.currentSrc||av?.src||'';\n" +
        "   const prior=rows.get(key)||{};\n" +
        "   rows.set(key,{id:key,title:(!bad(title)?title:prior.title||'').slice(0,150),author:(!bad(author)?author:prior.author||'').slice(0,50),cover:(cover.startsWith('https://')?cover:prior.cover||'').slice(0,2048),avatar:(avatar.startsWith('https://')?avatar:prior.avatar||'').slice(0,2048)});\n" +
        "  }\n" +
        "  if(rows.size)return [...rows.values()];\n" +
        "  return document.readyState==='complete'?'empty':'loading';\n" +
        " }\n" +
        " if(location.origin!=='https://www.douyin.com')return 'route';\n" +
        " const path=location.pathname, query=new URL(location.href).searchParams;\n" +
        " if(/^\\/jingxuan\\/?$/.test(path))return 'featured';\n" +
        " if(/^\\/(login|passport)(\\/|$)/.test(path))return 'login';\n" +
        " const visible=e=>e?.getClientRects().length;\n" +
        " const selected=[...document.querySelectorAll('[role=tab][aria-selected=true],[data-e2e][aria-current=page]')].filter(visible).map(e=>e.innerText?.trim());\n" +
        " const collection=/^\\/user\\/[^/]+\\/?$/.test(path)&&(query.get('showTab')==='favorite_collection'||selected.includes('收藏'));\n" +
        " if(!(tab===0&&/^\\/(recommend\\/?)?$/.test(path)||tab===1&&/^\\/follow\\/?$/.test(path)||tab===2&&collection||tab===3&&path.startsWith('/search/')))return 'route';\n" +
        " const rows=new Map();\n" +
        " const clean=s=>String(s||'').replace(/\\s+/g,' ').trim();\n" +
        " const badTitle=s=>!s||/^\\d{17,20}$/.test(s)||/^(封面|视频封面|作品封面|头像|用户头像|抖音|抖音视频|点击查看|加载中|视频|无标题)$/.test(s)||/^抖音作品\\s*\\d+$/.test(s);\n" +
        " const badAuthor=s=>!s||/^(关注|已关注|互相关注|抖音|未知作者|作者|登录|推荐|首页|精选|直播)$/.test(s);\n" +
        " const pickNodes=(el,sel)=>{const out=[];if(typeof el.querySelectorAll==='function')out.push(...Array.from(el.querySelectorAll(sel)||[]));if(typeof el.querySelector==='function'){const one=el.querySelector(sel);if(one&&!out.includes(one))out.push(one);}return out;};\n" +
        " function add(id,el){\n" +
        "  if(!/^\\d{17,20}$/.test(id)||(!rows.has(id)&&rows.size>=24))return;\n" +
        "  const imgs=typeof el.querySelectorAll==='function'?Array.from(el.querySelectorAll('img')||[]):[];\n" +
        "  const notBlur=i=>{const s=i&&(i.currentSrc||i.src||'');return s&&!s.includes('gaosi:');};\n" +
        "  const pic=imgs.find(i=>notBlur(i)&&(i.naturalWidth>=175||(typeof i.getBoundingClientRect==='function'&&i.getBoundingClientRect().width>=110)))||imgs.find(i=>notBlur(i)&&/^https:\\/\\/[^/]+\\.(?:douyinpic|byteimg|douyinstatic)\\.com\\//.test(i.currentSrc||i.src||''))||imgs.find(i=>i&&(i.naturalWidth>=175||(typeof i.getBoundingClientRect==='function'&&i.getBoundingClientRect().width>=110)));\n" +
        "  let title='';\n" +
        "  for(const n of pickNodes(el,'[data-e2e=video-desc],[data-e2e=feed-video-desc],[data-e2e=search-card-desc],[data-e2e=video-title],[data-e2e=detail-video-info] h1')){\n" +
        "   const t=clean(n?.innerText||n?.textContent);\n" +
        "   if(!badTitle(t)){title=t;break;}\n" +
        "  }\n" +
        "  if(!title){const alt=clean(pic?.alt);if(!badTitle(alt))title=alt;}\n" +
        "  let author='';\n" +
        "  for(const n of pickNodes(el,'[data-e2e=feed-video-nickname],[data-e2e=search-card-user-name],[data-e2e=video-author-name],[data-e2e=user-info] a,a[href*=\"/user/\"]')){\n" +
        "   const a=clean(n?.innerText||n?.textContent).replace(/^@+/,'').trim();\n" +
        "   if(!badAuthor(a)){author=a;break;}\n" +
        "  }\n" +
        "  const prior=rows.get(id)||{};\n" +
        "  const cover=pic?.currentSrc||pic?.src||'';\n" +
        "  const avNode=pickNodes(el,'[data-e2e=feed-video-avatar] img,[data-e2e=user-avatar] img,a[href*=\"/user/\"] img,img[alt*=\"头像\"]').find(i=>i&&/^https:\\/\\//.test(i.currentSrc||i.src||''));\n" +
        "  const avatar=avNode?.currentSrc||avNode?.src||'';\n" +
        "  rows.set(id,{id,title:(title||prior.title||'').slice(0,150),author:(author||prior.author||'').slice(0,50),cover:(cover.startsWith('https://')?cover:prior.cover||'').slice(0,2048),avatar:(avatar.startsWith('https://')?avatar:prior.avatar||'').slice(0,2048)});\n" +
        " }\n" +
        " const scope=document.querySelector?.('main,[role=main]')||document;\n" +
        " const cards=scope.querySelectorAll('[data-e2e=feed-active-video],[data-e2e=feed-video],[data-e2e-vid],[data-aweme-id],[data-video-id]');\n" +
        " for(const e of cards){\n" +
        "  if(e.closest('aside,nav,[role=dialog]'))continue;\n" +
        "  const id=e.getAttribute('data-e2e-vid')||e.getAttribute('data-aweme-id')||e.getAttribute('data-video-id');\n" +
        "  if((tab!==2&&tab!==3)||visible(e))add(id,e);\n" +
        " }\n" +
        " for(const a of scope.querySelectorAll('a[href*=\"/video/\"],a[href*=\"modal_id=\"]')){\n" +
        "  if(a.origin!==location.origin||!visible(a)||a.closest('aside,nav,[role=dialog]'))continue;\n" +
        "  const m=a.pathname.match(/^\\/video\\/(\\d{17,20})\\/?$/);\n" +
        "  const id=m?.[1]||(a.pathname===path&&a.href?new URL(a.href).searchParams.get('modal_id'):'');\n" +
        "  add(id,a.closest('li')||a);\n" +
        " }\n" +
        " if(rows.size)return [...rows.values()];\n" +
        " const labels=[...document.querySelectorAll('button,[role=dialog],h1,h2')].filter(visible).map(e=>(e.innerText||'').trim().slice(0,120));\n" +
        " if(labels.some(s=>/安全验证|请完成验证|拖动滑块/.test(s)))return 'verify';\n" +
        " if(labels.some(s=>/扫码登录|登录后即可|请先登录|^登录$/.test(s)))return 'login';\n" +
        " return document.readyState==='complete'?'empty':'loading';\n" +
        "})";
    static String listScript(int tab){return LIST+"("+tab+")";}
    // The background catalog must never compete with the native player's audio.
    static String backgroundScript(int tab){
        return "(()=>{if(location.origin!=='https://www.douyin.com'&&(location.origin!=='https://live.douyin.com'||"+tab+"!==4))return 'route';"+
            "if(!window.__abCatalogMuted){window.__abCatalogMuted=true;"+
            "document.addEventListener('play',e=>{if(e.target instanceof HTMLMediaElement)e.target.muted=true},true);}"+
            "document.querySelectorAll('video,audio').forEach(v=>{v.muted=true});return "+listScript(tab)+"})()";
    }
    static boolean hasRows(String rows){
        return rows!=null&&rows.startsWith("[{")&&rows.length()<95000;
    }
    static String problem(String value){
        if(value!=null)for(String key:new String[]{"route","featured","login","verify","empty","loading"})
            if(value.equals("\""+key+"\""))return key;
        return "script";
    }
    private final Handler handler=new Handler(Looper.getMainLooper());
    private WebView view;
    private int tab;
    private boolean immersive, redirected, attemptedExpand;
    private int attempts, generation;
    private final Runnable probe=this::inspect;

    // Only click a verified Recommendation link on a mistaken Featured landing.
    static final String RECOMMEND =
        "(()=>{if(location.origin!=='https://www.douyin.com'||!/^\\/jingxuan\\/?$/.test(location.pathname))return false;"+
        "const a=Array.from(document.links).find(a=>a.origin===location.origin&&a.pathname==='/'&&"+
        "a.innerText.trim()==='推荐'&&new URL(a.href).searchParams.get('recommend')==='1'&&a.getClientRects().length);"+
        "if(!a)return false;a.click();return true;})()";

    // Use the site's page-wide player, not Android's separate fullscreen activity.
    static final String EXPAND =
        "(()=>{if(location.origin!=='https://www.douyin.com'||location.pathname!=='/')return false;"+
        "const f=document.querySelector('[data-e2e=feed-active-video]'),v=f?.querySelector('video');"+
        "if(!v||v.readyState<2)return false;const r=v.getBoundingClientRect();"+
        "if(r.width>=innerWidth*.96&&r.top<8)return true;"+
        "const b=f.querySelector('[data-e2e=xgplayer-page-full-screen] .xgplayer-icon');"+
        "if(!b||r.width<innerWidth*.4||r.height<innerHeight*.4)return false;b.click();return true;})()";

    static final String TOGGLE =
        "(()=>{if(location.origin!=='https://www.douyin.com')return false;"+
        "const v=document.querySelector('[data-e2e=feed-active-video] video');"+
        "if(!v||v.readyState<2)return false;if(v.paused)v.play().catch(()=>{});else v.pause();return true;})()";

    void select(WebView w,int index,boolean wide){
        stop();
        view=w;tab=DouyinRoutes.valid(index);
        immersive=wide;redirected=false;attemptedExpand=false;attempts=0;
        if(tab==0)schedule(300);
    }
    void stop(){
        ++generation;
        handler.removeCallbacks(probe);
        view=null;
    }
    void visible(){
        if(view!=null && tab==0 && attempts<28 && !attemptedExpand)schedule(100);
    }
    private void schedule(int delay){
        handler.removeCallbacks(probe);
        handler.postDelayed(probe,delay);
    }
    private void inspect(){
        if(view==null || tab!=0 || ++attempts>28)return;
        String url=view.getUrl();
        if(!DouyinRoutes.allowed(url)){schedule(500);return;}
        boolean featured=DouyinRoutes.featured(url);
        if(featured && redirected)return;
        if(!featured && (!immersive || attemptedExpand || DouyinRoutes.section(url)!=0))return;
        final int token=generation;
        view.evaluateJavascript(featured ? RECOMMEND : EXPAND,result->{
            if(token!=generation || view==null)return;
            if("true".equals(result)){
                if(featured){redirected=true;schedule(750);}
                else attemptedExpand=true;
            }else schedule(attempts<8?400:850);
        });
    }
}
