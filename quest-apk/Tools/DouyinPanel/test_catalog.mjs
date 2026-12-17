import { readFileSync } from "node:fs";
import { runInNewContext } from "node:vm";
import assert from "node:assert/strict";

const java = readFileSync(new URL("../../Assets/Plugins/Android/DouyinSite.java", import.meta.url), "utf8");
const literal = java.split("private static final String LIST =")[1].split("static String listScript")[0];
const script = [...literal.matchAll(/"(?:[^"\\]|\\.)*"/g)].map(m=>JSON.parse(m[0])).join("");
const origin = "https://www.douyin.com";
const id = "1234567890123456789";
const card = {
    origin, pathname: "/video/" + id,
    getAttribute: key => key === "data-e2e-vid" ? id : null,
    getClientRects: () => [1], closest: () => null,
    querySelectorAll: () => [{naturalWidth: 280, src: "https://x.douyinpic.com/cover", alt:"title"}],
    querySelector: q => q.includes("nickname") ? {innerText:"author"} : null
};
function read(section, url, elements=[card,card], labels=[]) {
    const location = new URL(url, origin);
    const document = {readyState:"complete", querySelectorAll: sel =>
        sel.startsWith("button,") ? labels : sel.startsWith("[role=tab]") ? [] :
        sel.startsWith("a[") ? elements.filter(e=>e.pathname) : elements};
    return runInNewContext(script + "(" + section + ")", { URL, location, document });
}
for (const tab of [0,1,2,3]) {
    for (const path of ["/jingxuan", "/jingxuan/?recommend=1", "/login", "https://other.invalid/"]) {
        assert.equal(read(tab, path),path.startsWith("/jingxuan")?"featured":path==="/login"?"login":"route");
    }
}
for (const [tab, path] of ["/?recommend=1&from_nav=1","/follow","/user/self?showTab=favorite_collection","/search/test?type=video"].entries()) {
    for (const other of [0,1,2,3]) {
        const rows = read(other, path);
        if(tab!==other){assert.equal(rows,"route");continue;}
        assert.equal(rows.length, 1);
        if (rows.length) {
            assert.equal(rows[0].id, id);
            assert.equal(rows[0].title, "title");
            assert.equal(rows[0].author, "author");
            assert.equal(rows[0].cover, "https://x.douyinpic.com/cover");
        }
    }
}
assert.equal(read(2, "/user/self?showTab=post"), "route");
assert.equal(read(0, "/", []), "empty");
assert.equal(read(1, "/follow", [], [{...card,innerText:"扫码登录"}]), "login");
assert.equal(read(0, "/", [], [{...card,innerText:"请完成验证"}]), "verify");
const changed={...card,pathname:undefined,getAttribute:k=>k==="data-aweme-id"?id:null};
assert.equal(read(0,"/recommend",[changed])[0].id,id);
assert.equal(read(2,"/user/myprofile?showTab=favorite_collection",[changed])[0].id,id);
assert.equal(read(1,"/follow",[{...card,getAttribute:()=>null,pathname:"/follow",href:origin+"/follow?modal_id="+id}])[0].id,id);
assert.equal(read(0,"/",[{...card,closest:()=>({})}]),"empty");
// A vertical feed usually exposes only the active video and its neighbors.
// Moving one step should retain the overlap and reveal the next unique work.
const feed = new Set();
for(let offset=0;offset<19;offset++){
    const work=i=>({...card, pathname:undefined,
        getAttribute:key=>key==="data-e2e-vid" ? String(BigInt(id)+BigInt(i)) : null});
    const rows=read(0,"/",[work(offset), work(offset+1), work(offset+1)]);
    assert.equal(rows.length,2);
    for(const row of rows)feed.add(row.id);
    assert.equal(feed.size,offset+2);
}
assert.equal(feed.size,20);
// Generic alt / button text filtering and same-ID enrichment when a late card fills missing fields.
const sparseCard = {
    origin, pathname: "/video/" + id,
    getAttribute: key => key === "data-e2e-vid" ? id : null,
    getClientRects: () => [1], closest: () => null,
    querySelectorAll: sel => sel === "img"
        ? [{naturalWidth: 280, src: "https://x.douyinpic.com/cover", alt: "视频封面"}]
        : sel.includes("nickname") ? [{innerText: "关注"}] : [],
    querySelector: () => null
};
const richCard = {
    origin, pathname: "/video/" + id,
    getAttribute: key => key === "data-e2e-vid" ? id : null,
    getClientRects: () => [1], closest: () => null,
    querySelectorAll: sel => sel === "img"
        ? [{naturalWidth: 280, src: "https://x.douyinpic.com/cover2", alt: "fallback"}]
        : sel.includes("video-desc") ? [{innerText: "真实作品文案"}]
        : sel.includes("nickname") ? [{innerText: "关注"}, {innerText: "@真实作者"}] : [],
    querySelector: () => null
};
const sparseOnly = read(0, "/", [sparseCard]);
assert.equal(sparseOnly.length, 1);
assert.equal(sparseOnly[0].title, "");
assert.equal(sparseOnly[0].author, "");
const merged = read(0, "/", [sparseCard, richCard]);
assert.equal(merged.length, 1);
assert.equal(merged[0].title, "真实作品文案");
assert.equal(merged[0].author, "真实作者");
// Live room discovery on https://live.douyin.com/ (tab=4).
const liveLink = {
    href: "https://live.douyin.com/123456789",
    getClientRects: () => [1], closest: () => null,
    querySelectorAll: sel => sel === "img"
        ? [{naturalWidth: 320, src: "https://p3.douyinpic.com/live.jpg", alt: "直播封面"}]
        : [{innerText: "晚间音乐直播间"}, {innerText: "主播小王"}]
};
const liveDoc = {readyState: "complete", querySelectorAll: sel => sel === "a[href]" ? [liveLink] : []};
const liveRows = runInNewContext(script + "(4)", { URL, location: new URL("https://live.douyin.com/"), document: liveDoc });
assert.equal(liveRows.length, 1);
assert.equal(liveRows[0].id, "live:123456789");
assert.equal(liveRows[0].title, "晚间音乐直播间");
assert.equal(liveRows[0].author, "主播小王");
assert.equal(liveRows[0].cover, "https://p3.douyinpic.com/live.jpg");
console.log("PASS: featured and login pages excluded, distinct feed routes, title, author, cover, deduplication, enrichment, live.");
