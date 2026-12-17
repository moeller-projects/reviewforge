import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
const source = await readFile(new URL('../../src/ReviewForge.Service/wwwroot/dashboard-commands.js', import.meta.url), 'utf8');
const { attach, detach, savePreferences } = await import(`data:text/javascript;base64,${Buffer.from(source).toString('base64')}`);
globalThis.localStorage = { getItem: () => null, setItem() {} };
function fixture() {
    const listeners = new Map(), documentListeners = new Map(), calls = [];
    let modal;
    const doc = { body: {}, querySelectorAll: () => modal ? [modal] : [], addEventListener: (n,f) => documentListeners.set(n,f), removeEventListener: n => documentListeners.delete(n) };
    const root = { isConnected: true, ownerDocument: doc, contains: target => target !== 'outside', dataset: { shortcutKeys: JSON.stringify({j:'next',k:'previous',a:'approve',r:'reject',d:'defer',n:'new-review'}) }, addEventListener: (n,f) => listeners.set(n,f), removeEventListener: n => listeners.delete(n) };
    const target = kind => ({ closest: s => s.includes(kind) ? {} : null });
    const fire = (key,target,extra={}) => { let prevented=false; const e={key,target,preventDefault(){prevented=true;this.defaultPrevented=true;},...extra}; listeners.get('keydown')?.(e); documentListeners.get('keydown')?.(e); return prevented; };
    attach(root,{invokeMethodAsync:(...args)=>{calls.push(args);return Promise.resolve()}}); savePreferences(root,true,true);
    return {root,doc,calls,target,fire,documentListeners,setModal:v=>modal=v};
}
test('palette works from ordinary buttons and editing fields without stealing typing or duplicating bubbled commands', () => {
    const f=fixture();
    assert.equal(f.fire('k',f.target('button'),{ctrlKey:true}),true);
    assert.equal(f.fire('k',f.target('input'),{metaKey:true}),true);
    assert.equal(f.fire('a',f.target('textarea')),false);
    assert.equal(f.fire('n',f.doc.body),true);
    assert.deepEqual(f.calls.map(c=>c[1]),['commands','commands','new-review']);
    detach(f.root); assert.equal(f.documentListeners.size,0);
});
test('active finding dialog supports status/navigation while unrelated or palette dialogs keep background inert', () => {
    const f=fixture(), target=f.target('h2');
    const dialog={dataset:{commandScope:'findings'},contains:t=>t===target,querySelector:()=>null};
    f.setModal(dialog);
    assert.equal(f.fire('j',target),true); assert.equal(f.fire('r',target),true);
    assert.equal(f.fire('a',f.target('div')),false);
    dialog.dataset.commandScope='confirmation'; assert.equal(f.fire('a',target),false);
    dialog.dataset.commandScope='findings'; dialog.querySelector=()=>({}); assert.equal(f.fire('a',target),false);
    assert.deepEqual(f.calls.map(c=>c[1]),['next','reject']); detach(f.root);
});

test('palette Enter confirms only a non-composed non-repeated event on its own search field', () => {
    const f=fixture(); let clicked=0;
    const input={value:'approve',closest:s=>s.includes('input') || s==='[data-palette-search]' ? input : null};
    const palette={dataset:{paletteQuery:'approve'},querySelector:()=>({click(){clicked++;}})};
    f.setModal({dataset:{commandScope:'findings'},contains:t=>t===input,querySelector:()=>palette});
    assert.equal(f.fire('Enter',input),true); assert.equal(clicked,1);
    for (const extra of [{isComposing:true},{keyCode:229},{repeat:true},{ctrlKey:true},{metaKey:true},{altKey:true}]) {
        f.fire('Enter',input,extra); assert.equal(clicked,1);
    }
    input.value='reject';
    f.fire('Enter',input); assert.equal(clicked,1); // Server-filtered results have not caught up.
    detach(f.root);
});
test('palette arrows select enabled action and run results without stealing typing or using stale filtered results', () => {
    const f=fixture();
    const input={value:'run',closest:s=>s.includes('input') || s==='[data-palette-search]' ? input : null};
    const results=Array.from({length:3},(_,i)=>({disabled:i===1,
        closest:s=>s==='[data-palette-command]' ? results[i] : null,
        focus(){f.doc.activeElement=this;},click(){throw Error('Arrows must never execute commands');}}));
    const palette={dataset:{paletteQuery:'run'},querySelectorAll:()=>results.filter(r=>!r.disabled)};
    f.setModal({dataset:{commandScope:'findings'},contains:t=>t===input || results.includes(t),querySelector:()=>palette});
    assert.equal(f.fire('ArrowDown',input),true); assert.equal(f.doc.activeElement,results[0]);
    assert.equal(f.fire('ArrowDown',results[0]),true); assert.equal(f.doc.activeElement,results[2]);
    assert.equal(f.fire('ArrowUp',results[2]),true); assert.equal(f.doc.activeElement,results[0]);
    assert.equal(f.fire('ArrowUp',input),true); assert.equal(f.doc.activeElement,results[2]);
    assert.equal(f.fire('Home',results[2]),true); assert.equal(f.doc.activeElement,results[0]);
    assert.equal(f.fire('End',results[0]),true); assert.equal(f.doc.activeElement,results[2]);
    assert.equal(f.fire('Home',input),false); // Native text navigation.
    assert.equal(f.fire('Enter',results[0]),false); // Native button activation owns selection.
    input.value='different query';
    assert.equal(f.fire('ArrowDown',input),true); assert.equal(f.doc.activeElement,results[2]);
    input.value='run'; palette.querySelectorAll=()=>[];
    assert.equal(f.fire('ArrowDown',input),false);
    assert.equal(f.calls.length,0); detach(f.root);
});

test('body-level palette chooses the visible page scope regardless of registration order', () => {
    for (const order of ['parent-first','child-first']) {
        const handlers=new Set(), calls=[];
        const doc={body:{},querySelectorAll:()=>[],addEventListener:(n,f)=>handlers.add(f),removeEventListener:(n,f)=>handlers.delete(f)};
        const child={isConnected:true,ownerDocument:doc,dataset:{},contains:t=>t===child,addEventListener(){},removeEventListener(){}};
        const parent={isConnected:true,ownerDocument:doc,dataset:{},contains:t=>t===child || t===parent,addEventListener(){},removeEventListener(){}};
        const attachOne=(root,name,mode)=>attach(root,{invokeMethodAsync:(...args)=>{calls.push([name,args[1]]);return Promise.resolve()}},mode);
        if(order==='parent-first'){attachOne(parent,'nav','navigation');attachOne(child,'page','findings')}
        else {attachOne(child,'page','findings');attachOne(parent,'nav','navigation')}
        const event={key:'k',ctrlKey:true,target:doc.body,preventDefault(){this.defaultPrevented=true}};
        for(const handler of handlers) handler(event);
        assert.deepEqual(calls,[['page','commands']]);
        detach(child);detach(parent);assert.equal(handlers.size,0);
    }
});

test('enabling letters in Findings updates the persistent navigation scope before leaving the page', () => {
    const handlers=new Set(), calls=[];
    const doc={body:{},querySelectorAll:()=>[],addEventListener:(n,f)=>handlers.add(f),removeEventListener:(n,f)=>handlers.delete(f)};
    const child={isConnected:true,ownerDocument:doc,dataset:{shortcutKeys:'{"n":"new-review"}'},contains:t=>t===child,addEventListener(){},removeEventListener(){}};
    const parent={isConnected:true,ownerDocument:doc,dataset:{shortcutKeys:'{"n":"new-review"}'},contains:t=>t===child || t===parent,addEventListener(){},removeEventListener(){}};
    attach(parent,{invokeMethodAsync:(...args)=>{calls.push(args[1]);return Promise.resolve()}},'navigation');
    attach(child,{invokeMethodAsync:()=>Promise.resolve()},'findings');
    savePreferences(child,true,false);
    child.isConnected=false;
    const event={key:'n',target:doc.body,preventDefault(){this.defaultPrevented=true}};
    for(const handler of handlers) handler(event);
    assert.deepEqual(calls,['new-review']);
    detach(child);detach(parent);
});
