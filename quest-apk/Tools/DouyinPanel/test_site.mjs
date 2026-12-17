import { readFileSync } from "node:fs";
import { runInNewContext } from "node:vm";
import assert from "node:assert/strict";

const src = readFileSync(new URL("../../Assets/Plugins/Android/DouyinSite.java", import.meta.url), "utf8");
function code(name) {
    const chunk = src.split("static final String " + name + " =")[1].split('})()";')[0] + '})()"';
    return [...chunk.matchAll(/"(?:[^"\\]|\\.)*"/g)].map(m => JSON.parse(m[0])).join("");
}
const origin = "https://www.douyin.com";
const location = { origin, pathname: "/jingxuan" };
let clicks = 0;
const link = {
    origin, pathname: "/", href: origin + "/?recommend=1&from_nav=1",
    innerText: "推荐", getClientRects: () => [1], click: () => clicks++
};
const video = {
    readyState: 4, paused: false,
    pause(){ this.paused = true; },
    play(){ this.paused = false; return Promise.resolve(); },
    getBoundingClientRect: () => ({width:1108, height:463, top:56})
};
const container = { querySelector: q => q === "video" ? video : {click: () => clicks++} };
const document = { links: [link], querySelector: q => q.endsWith(" video") ? video : container };
const run = name => runInNewContext(code(name), { location, document, URL, innerWidth:1280, innerHeight:578 });
assert.equal(run("RECOMMEND"),true);
for(const path of ["/", "/follow", "/user/self", "/login", "/jingxuan/other"]){
    location.pathname=path;
    assert.equal(run("RECOMMEND"),false);
}
location.pathname="/jingxuan";
link.origin="https://www.douyin.com.invalid";
assert.equal(run("RECOMMEND"),false);
assert.equal(clicks,1);
location.pathname="/";
assert.equal(run("EXPAND"),true);
assert.equal(clicks,2);
video.getBoundingClientRect=()=>({width:1280,height:531,top:0});
assert.equal(run("EXPAND"),true);
assert.equal(clicks,2);
assert.equal(run("TOGGLE"),true);
assert.equal(video.paused,true);
assert.equal(run("TOGGLE"),true);
assert.equal(video.paused,false);
location.origin="https://other.invalid";
assert.equal(run("TOGGLE"),false);
assert.equal(run("EXPAND"),false);
assert.equal(clicks,2);
console.log("PASS: recommendation navigation, protected routes, origin, page-wide mode, play and pause.");
