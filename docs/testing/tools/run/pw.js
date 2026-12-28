// usage: node pw.js <user> <script.js|-> ; helper module
const { chromium } = require('playwright'); const fs=require('fs');
const S=process.env.ERP_TEST_DIR, B='http://sample.install.test:5280';
exports.B=B; exports.S=S;
exports.open=async(user,o={})=>{
  const b=await chromium.launch({args:['--host-resolver-rules=MAP sample.install.test 127.0.0.1','--unsafely-treat-insecure-origin-as-secure='+B,'--no-sandbox','--no-proxy-server']});
  const f=`${S}/auth-${user}.json`;
  const ctx=await b.newContext({viewport:{width:o.w||1280,height:o.h||900},deviceScaleFactor:o.scale||1,timezoneId:'Asia/Karachi',locale:'en-GB'});
  await ctx.addInitScript(()=>{if(!crypto.randomUUID)crypto.randomUUID=()=>'10000000-1000-4000-8000-100000000000'.replace(/[018]/g,c=>(+c^crypto.getRandomValues(new Uint8Array(1))[0]&15>>+c/4).toString(16))}); const p=await ctx.newPage(); p.errs=[]; p.on('pageerror',e=>p.errs.push(String(e))); p.on('response',r=>{if(r.status()>=400&&r.url().includes('/api/'))p.errs.push(r.status()+' '+r.request().method()+' '+r.url().replace(B,''))});
  await p.goto(B+'/'); await p.waitForLoadState('networkidle');
  const inp=p.locator('input'); await inp.first().fill(user+'@sample.test');
  await p.locator('input[type=password]').fill('Sample-Horse-2026!'); await p.keyboard.press('Enter');
  await p.waitForSelector('nav',{timeout:20000}); await p.waitForLoadState('networkidle');
  p.go=async(path)=>{ // stay signed in: navigate inside the app
    await p.evaluate(x=>{history.pushState({},'',x);dispatchEvent(new PopStateEvent('popstate'))},path); await p.waitForTimeout(400); await p.waitForLoadState('networkidle').catch(()=>{}); await p.waitForTimeout(300)};
  p.txt=async(n=3500)=>{const t=await p.locator('main').innerText().catch(()=>p.locator('body').innerText()); return t.replace(/\n{2,}/g,'\n').slice(0,n)};
  p.shot=(name,opt={})=>p.screenshot({path:`${S}/shots/${name}.png`,...opt});
  p.done=()=>b.close(); return p;
};
