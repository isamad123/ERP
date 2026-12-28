// The web pages as one of the invented people. A script beside it:  import {as,go,txt,shot,browser} from './browser.mjs'; const p=await as('ayesha'); await go(p,'/me/profile'); console.log(await txt(p)); await browser.close();
// as(who,{width,height,scale,lang:'ur'}) signs in; pick(page,label,option) chooses in a list; dlg(page) reads the open dialog; pictures land in $TEST_DIR/shots.
import { createRequire } from 'module'; import fs from 'fs';
const require = createRequire(new URL('../../../../web/apps/web/x.js', import.meta.url)); const { chromium } = require('playwright');
const DIR=process.env.TEST_DIR??'/srv/erp-test', CODE=process.env.CODE??'sample', U=`http://${CODE}.localhost:5180`, PW=fs.readFileSync(`${DIR}/password`,'utf8').trim();
fs.mkdirSync(`${DIR}/shots`,{recursive:true});
export const browser = await chromium.launch();
export async function as(who, o={}) {
  const w=o.width??1280;
  const ctx = await browser.newContext({ baseURL:U, viewport:{width:w,height:o.height??900}, deviceScaleFactor:o.scale??1, locale:'en-GB', timezoneId:'Asia/Karachi' });
  if(o.lang) await ctx.addInitScript(l=>localStorage.setItem('erp.display',JSON.stringify({language:l,theme:'light',density:'standard'})),o.lang);
  const p = await ctx.newPage(); p.setDefaultTimeout(12000);
  p.on('pageerror',e=>console.log('PAGEERROR',e.message));
  await p.goto('/'); await p.waitForSelector('input'); const i=p.locator('input');
  await i.nth(0).fill(`${who}@${CODE}.test`); await p.locator('input[type=password]').fill(PW); await p.keyboard.press('Enter');
  await p.locator('input[type=password]').waitFor({state:'detached',timeout:20000}); await p.waitForSelector('main h1',{timeout:20000}); return p;
}
export const txt = async (p,sel='main') => (await p.locator(sel).first().innerText()).replace(/\n{2,}/g,'\n');
export async function go(p,path){ await p.goto(path); await p.waitForLoadState('networkidle'); await p.waitForTimeout(500); }
export const shot=(p,n,full=true)=>p.screenshot({path:`${DIR}/shots/${n}.png`,fullPage:full});
process.on('uncaughtException',e=>{console.log('FAIL',String(e.message).split('\n')[0]);process.exit(1)}); process.on('unhandledRejection',e=>{console.log('FAIL',String(e.message??e).split('\n')[0]);process.exit(1)});
export async function pick(p,label,opt){ const d=await p.locator('[role=dialog]').count()?p.locator('[role=dialog]').last():p; await d.getByRole('button',{name:label}).last().click(); await p.getByRole('option',{name:opt}).first().click(); await p.waitForTimeout(200); }
export const dlg=async(p)=>(await p.locator('[role=dialog]').last().innerText().catch(()=>'(no dialog)')).replace(/\n+/g,' | ');
export const all=(...f)=>Promise.all(f.map(async x=>{try{await x()}catch(e){console.log('ERR',String(e.message).split('\n')[0])}}));
