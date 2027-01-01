import * as data from "./ideData.js";
import * as recovery from "./ideRecovery.js";
import {esc,mountEdit,examplePlot,starter,orders} from "./ideEditor.js";

const paths={
 new:"M5 3h9l5 5v13H5z M14 3v6h5 M9 14h6 M12 11v6",
 open:"M3 18V5h7l2 3h9v3 M2 19l3-8h17l-3 8z",
 import:"M4 15v5h16v-5 M12 3v12 M7 10l5 5 5-5",
 link:"M8 15l8-8 M6 10l-2 2a5 5 0 0 0 7 7l3-3 M10 8l3-3a5 5 0 0 1 7 7l-2 2",
 save:"M4 3h13l4 4v14H4z M8 3v6h8V3 M8 21v-7h9v7",
 run:"M6 4l13 8-13 8z",stop:"M6 6h12v12H6z",split:"M3 4h18v16H3z M12 4v16",
 down:"M3 4h18v16H3z M3 12h18",detach:"M13 4h7v7 M20 4l-10 10 M10 5H4v15h15v-6",
 explorer:"M3 4h18v16H3z M9 4v16", inspector:"M3 4h18v16H3z M15 4v16",
 console:"M3 4h18v16H3z M3 14h18",output:"M4 6l6 6-6 6 M13 18h7",
 search:"M17 10A7 7 0 1 1 3 10a7 7 0 1 1 14 0 M15 15l6 6",custom:"M3 6h18 M3 12h18 M3 18h18 M8 4v4 M16 10v4 M10 16v4",
 settings:"M4 6l4-3 4 2 4-2 4 3-1 5 2 4-4 5-5-1-5 1-4-5 2-4z M15 12a3 3 0 1 0-6 0a3 3 0 1 0 6 0",
 script:"M8 7l-5 5 5 5 M16 7l5 5-5 5 M14 4l-4 16", notebook:"M5 3h15v18H5z M2 7h5 M2 12h5 M2 17h5 M11 8h5",
 data:"M3 4h18v16H3z M3 9h18 M3 14h18 M10 9v11",plot:"M3 4v16h18 M6 15l5-6 4 3 6-8",
 close:"M6 6l12 12M18 6L6 18",plus:"M5 12h14 M12 5v14",theme:"M21 12a9 9 0 1 0-9 9q2 0 1-3t3-3q5 1 5-3 M7 11h.5 M10 7h.5 M15 8h.5",
 history:"M4 4v6h6 M4 10a8 8 0 1 1 1 7 M12 7v5l3 2",tools:"M3 3h7v7H3z M14 3h7v7h-7z M3 14h7v7H3z M14 14h7v7h-7z",
 assistant:"M4 4h16v12H10l-5 4v-4H4z M8 9h8 M8 12h5",
 more:"M5 12h.1M12 12h.1M19 12h.1",files:"M8 3h9l4 4v10H8z M4 7v14h13",check:"M4 12l5 5L20 6"
};
const labels={
 new:"New script",notebook:"New notebook",source:"Open script or notebook…",open:"Open Dataset",import:"Import copy",link:"Link dataset",save:"Save as…",close:"Close document",
 find:"Find in document",rename:"Rename document",search:"Search commands",explorer:"Explorer",inspector:"Inspector",console:"Output panel",theme:"Color theme",custom:"Customize toolbar",reset:"Reset layout",
 run:"Run",stop:"Stop",all:"Run all cells",clear:"Clear output",split:"Move to side",down:"Move below",join:"Join groups",detach:"Move to new window",floatGroup:"Move group to window",back:"Return to main window",
 history:"Recovery history",retention:"Recovery retention",tools:"All tools",settings:"Settings",files:"Project files",sample:"Example CSV",plot:"Example plot",example:"Example script",shortcuts:"Keyboard shortcuts",original:"Original dashboard",project:"Switch local project",assistant:"AI chat",undo:"Undo",redo:"Redo"
};
const menus={File:"new notebook source open import link save project close",Edit:"undo redo find rename search",View:"assistant explorer inspector console theme custom tools reset",Data:"open import link sample plot",Run:"run all stop clear",Window:"split down join detach floatGroup back history retention",Help:"shortcuts original"};
const shortcuts={new:"Ctrl+Alt+N",open:"Ctrl+O",save:"Ctrl+S",run:"Ctrl+Enter",search:"Ctrl+Shift+P",explorer:"Ctrl+B",console:"Ctrl+J",find:"Ctrl+F",close:"Alt+W"};
const defaults=["new","open","import","save","|","run","stop","|","split","detach"];
const themes=["Graphite & Teal","Deep Navy & Blue","Light Slate & Cobalt"];
const uid=()=>crypto.randomUUID(), icon=name=>'<svg viewBox="0 0 24 24" aria-hidden="true"><path d="'+(paths[name]||paths.tools)+'"/></svg>';
const blank=()=>({left:242,right:244,bottom:170,ratio:55,axis:"x",explorer:true,inspector:false,console:true});
const fresh=()=>({version:1,docs:[],active:null,groups:[],layout:blank(),theme:0,toolbar:[...defaults],days:30});
const script=(title,text="")=>({id:uid(),kind:"script",lang:"Python",title,text,group:0});
let app;
export async function start(root,host,bridge,journal,scope,desktop,tools){
    app?.dispose();app=new Workspace(root,host,bridge,journal,scope,desktop,tools);
    await app.start();
}
export function route(path){app?.route(path)}
export const showDialog=dialog=>dialog.showModal();
export function dispose(host){if(app?.host===host){app.dispose();app=null}}
class Workspace {
    constructor(root,host,bridge,journal,scope,desktop,tools){
        Object.assign(this,{root,host,bridge,journal,scope,desktop,tools});
        this.state=fresh();this.abort=new AbortController();this.jobs=new Map();this.views=new Map();this.windows=new Map();
        this.catalog=[];this.panel="files";this.bottom="Output";this.info=new Map();this.figures=new Map();
        this.token=location.hash.match(/^#float=([\w-]{16,100})$/)?.[1];
        this.$=s=>host.querySelector(s);
        this.on=(target,type,fn)=>target.addEventListener(type,fn,{signal:this.abort.signal});
        this.schedule=this.schedule.bind(this);
    }
    get doc(){return this.state.docs.find(d=>d.id===this.state.active&&!d.float)}
    get docs(){return this.state.docs.filter(d=>!d.float)}
    get layout(){return this.state.layout}
    call(name,...args){return this.bridge.invokeMethodAsync(name,...args)}
    async start(){
        this.host.innerHTML=`
        <div class="ide-menu">
          <button class="ide-brand" data-cmd="files" title="Project files"><svg viewBox="0 0 32 30"><path stroke="none" fill="currentColor" d="M1 27 14 3h5l13 24h-7L16.5 11 8 27zM12 27l4.5-9 4.5 9z"/></svg>AIMRAN</button>
          <div class="menu-items">${Object.keys(menus).map(n=>'<button data-menu="'+n+'">'+n+'</button>').join('')}</div>
          <button data-cmd="search" class="ide-search">${icon("search")} Search commands or tools <kbd>Ctrl Shift P</kbd></button>
          <span class="spacer"></span>${this.btn("assistant","AI chat")}<a href="ai-engine" class="runtime-link">${icon("output")}<span>Runtimes</span></a>${this.btn("theme")}${this.btn("settings")}<a href="login" class="account-link">Sign in</a>
        </div>
        <div class="ide-toolbar"></div>
        <div class="ide-stage">
          <div class="activity">${["files","search","data","plot","tools"].map(k=>this.btn(k)).join("")}<span class="spacer"></span>${this.btn("history")}${this.btn("custom")}</div>
          <div class="project-tree"></div>${this.handle("left")}
          <div class="ide-main"><div class="ide-groups"></div>${this.handle("bottom")}<div class="ide-bottom"></div></div>
          ${this.handle("right")}<div class="ide-inspect"></div>
        </div>
        <div class="ide-status"><button data-cmd="project"></button><a class="runtime" href="ai-engine" title="Check runtimes">Checking services…</a><span class="spacer"></span><button data-cmd="history" class="saved">Local workspace</button><span class="caret-pos"></span><span class="language"></span></div>
        <div class="ide-popup" hidden></div><div class="ide-toast" role="status" hidden></div>`;
        this.bind();
        if(this.token){this.child();return}
        try{
            this.originalScope=this.scope;
            let project="";
            try{project=localStorage.getItem("aimran.project."+this.originalScope)||""}catch{}
            if(project)this.scope="local-"+this.originalScope+"|"+project;
            const restored=await recovery.init(this.journal,this.scope);
            if(restored?.version===1)this.load(restored);
            else{
                this.state.project=project;
                const first=script("orders.py",starter);
                this.state.docs=[first,{id:uid(),title:"Daily orders",kind:"plot",group:1}];
                this.state.groups=this.docs.map(d=>d.id);this.state.active=first.id;
            }
        }catch(e){this.toast("Recovery unavailable. "+e.message)}
        this.ready=true;this.render();this.refreshCatalog();
        const refresh=async()=>{
            if(this.abort.signal.aborted||this.refreshing||document.hidden)return;
            this.refreshing=true;
            try{
                const h=await this.call("RuntimeHealth");
                this.$(".runtime").innerHTML=h.map(row=>'<span title="'+esc(row.name+" · "+row.state+" · "+row.milliseconds+" ms")+'"><i class="'+(row.state==="Ready"?'online':'')+'"></i>'+esc(row.name)+'</span>').join("");
            }catch{this.$(".runtime").textContent="Status unavailable"}
            finally{this.refreshing=false}
        };
        const account=await this.call("Account");
        const link=this.$(".account-link");
        if(account){link.textContent=account.name+" · "+account.role;link.href="profile"}
        let last=0;
        const active=()=>{
            if(account&&Date.now()-last>45000){last=Date.now();this.call("Active").catch(()=>{})}
        };
        this.on(window,"pointerdown",active);
        this.on(window,"keydown",active);
        this.on(document,"visibilitychange",refresh);
        refresh();this.poll=setInterval(refresh,15000);
    }
    load(state){
        for(const d of state.docs){delete d.float;if(d.runAt)d.previous=true;if(d.sample)this.sampleFile(d)}
        this.state=state;this.state.layout={...blank(),...state.layout};
    }
    route(path){
        if(this.token||!this.ready)return;
        this.$(".ide-popup").hidden=true;
        const kind=({"code-editor":"script",notebook:"notebook","data-viewer":"data"})[path];
        if(!kind)return;
        const found=this.docs.find(d=>d.kind===kind);
        if(found)this.activate(found);
        else if(kind==="data"){this.panel="data";this.layout.explorer=true;this.render()}
        else this.command(kind==="script"?"new":"notebook");
    }
    async refreshCatalog(){
        try{this.catalog=await data.catalog(this.scope);this.tree()}catch(e){this.toast(e.message)}
    }
    btn(id,label="",title=labels[id]||id){
        return '<button data-cmd="'+id+'" aria-label="'+esc(title)+'" title="'+esc(title+(shortcuts[id]?'  '+shortcuts[id]:''))+'">'+icon(id)+esc(label)+'</button>'
    }
    handle(name){return '<div role="separator" tabindex="0" aria-label="Resize '+name+'" aria-orientation="'+(name==="bottom"?"horizontal":"vertical")+'" class="ide-grip" data-resize="'+name+'"></div>'}
    toast(message){
        const x=this.$(".ide-toast");x.hidden=false;x.textContent=message;clearTimeout(this.notice);this.notice=setTimeout(()=>x.hidden=true,5500)
    }
    schedule(){
        if(!this.ready)return;
        if(this.token){this.send("update");return}
        if(this.timer)return;
        this.timer=setTimeout(()=>this.persist(),1200)
    }
    async persist(){
        clearTimeout(this.timer);this.timer=null;
        if(!this.ready||this.token)return;
        try{
            const status=await recovery.save(structuredClone(this.state),this.state.days);
            this.$(".saved").textContent=status;
            this.unprotected=/failed|unavailable/i.test(status);
            return !this.unprotected
        }catch(e){this.unprotected=true;this.$(".saved").textContent="Recovery failed";this.toast(e.message);return false}
    }
    change(doc){
        doc.revision=(doc.revision||0)+1;
        this.schedule();this.actions();
        this.host.querySelectorAll("[data-dirty]").forEach(e=>{if(e.dataset.dirty===doc.id)e.textContent=doc.dirty?"●":""});
        this.inspect()
    }
    pos(line,col){this.$(".caret-pos").textContent="Ln "+line+", Col "+col}
    size(){
        const l=this.layout,full=this.root.clientWidth,w=full-(parseFloat(this.root.style.getPropertyValue("--dock"))||0),h=this.root.clientHeight;
        const left=l.explorer&&full>720,right=l.inspector&&w>960;
        const css=this.host.style;
        css.setProperty('--left',left?Math.min(l.left,w*.3)+"px":"0px");
        css.setProperty('--right',right?Math.min(l.right,w*.28)+"px":"0px");
        css.setProperty('--bottom',l.console?Math.min(l.bottom,h*.46)+"px":"0px");
        css.setProperty('--ratio',l.ratio+"%");
        if(full<=720)css.setProperty('--left',this.mobileTree?"min(85vw,260px)":"0px");
        for(const [key,open] of Object.entries({left,right,bottom:l.console})){
            this.$('[data-resize="'+key+'"]').hidden=!open
        }
    }
    actions(){
        const d=this.doc,run=d?.kind==="script"||d?.kind==="notebook";
        this.host.querySelectorAll("[data-cmd]").forEach(b=>{
            const id=b.dataset.cmd;
            if(["run","stop","save","detach","split","close"].includes(id))
                b.disabled=id==="stop"?!this.jobs.has(d?.id):id==="run"?!run||this.jobs.has(d?.id)||d.lang==="SQL":id==="save"?!run:id==="detach"?!!this.token||!d:!d;
        });
        this.$(".language").textContent=d?.lang||d?.kind||"";
    }
    render(){
        this.root.dataset.theme=this.state.theme;
        this.size();
        const s=this.state,t=this.$(".ide-toolbar");
        t.innerHTML=(this.token?this.btn("back","Return to main"):'')+s.toolbar.map(k=>k==="|"?"<i></i>":this.btn(k,({new:"New",open:"Open Dataset",import:"Import",run:"Run"})[k]||"")).join("")+
            '<span class="spacer"></span>'+this.btn("custom")+"<i></i>"+["explorer","console","inspector"].map(k=>this.btn(k)).join("");
        if(this.token)this.host.classList.add("child-window");
        this.$(".ide-status button").innerHTML=icon("open")+esc(this.state.project||"Local workspace");
        for(const k of ["explorer","console","inspector"])t.querySelectorAll('[data-cmd="'+k+'"]').forEach(b=>b.setAttribute("aria-pressed",this.layout[k]));
        this.tree();this.groups();this.actions();this.inspect();this.output();
    }
    tree(){
        const s=this.state,p=this.panel;
        const item=(d,attr)=>'<button class="'+(d.id===s.active?'chosen':'')+'" '+attr+'="'+esc(d.id)+'">'+icon(d.kind)+'<span>'+esc(d.title)+'</span><small data-dirty="'+esc(d.id)+'">'+(d.dirty?'●':'')+'</small></button>';
        let html='<div class="tree-caption">'+({files:"Explorer",tools:"Tools",data:"Datasets"}[p])+'<span class="spacer"></span>'+this.btn("new")+this.btn("explorer","","Hide explorer")+'</div>';
        if(p==="tools"){
            for(const group of new Set(this.tools.map(t=>t.group))){
                html+='<details open><summary>'+esc(group)+'</summary>'+this.tools.filter(t=>t.group===group).map(t=>this.tool(t)).join("")+'</details>';
            }
        }else{
            html+='<button class="project-name" data-cmd="project">'+icon("open")+esc(s.project||"Local workspace")+'<span class="spacer"></span>⌄</button>';
            if(p==="files")html+='<details open><summary>Open documents <small>'+this.docs.length+'</small></summary>'+this.docs.map(d=>item(d,"data-focus")).join("")+'</details>';
            html+='<details open><summary>Project datasets</summary>'+this.catalog.map(d=>item(d,"data-catalog")).join("")+
                (this.catalog.length?"":'<div class="tree-hint">Imported files stay in this profile.</div>')+this.btn("import","Import copy…")+this.btn("link","Link dataset…")+'</details>';
            html+='<details open><summary>Examples</summary>'+this.btn("example","orders.py")+this.btn("sample","orders.csv")+this.btn("plot","Daily orders")+'</details>';
            if(p==="files")html+='<details open><summary>Workbench</summary>'+this.tools.filter(t=>["projects","data-cleaning","experiments","models","visualization"].includes(t.url)).map(t=>this.tool(t)).join("")+'</details>';
        }
        this.$(".project-tree").innerHTML=html;
        this.$(".activity").querySelectorAll("button").forEach(b=>b.classList.toggle("chosen",b.dataset.cmd===p&&this.layout.explorer))
    }
    tool(t){
        if(t.url==="")return this.btn("original","Overview");
        if(t.url==="code-editor"||t.url==="notebook")return this.btn(t.url==="notebook"?"notebook":"new",t.label);
        if(t.url==="data-viewer")return this.btn("data","Data viewer");
        return '<a href="'+esc(t.url)+'"><svg viewBox="0 0 24 24"><path d="'+esc(t.icon)+'"/></svg>'+esc(t.label)+'</a>'
    }
    groups(){
        const s=this.state,area=this.$(".ide-groups"),narrow=this.compact;
        if(!this.doc){
            // Preserve the current document of the other split when a tab moves away.
            const lost=s.docs.find(d=>d.id===s.active);
            const order=lost?[1-lost.group,lost.group]:[0,1];
            s.active=order.map(group=>s.groups[group]).find(id=>this.docs.some(d=>d.id===id))??this.docs[0]?.id;
        }
        const groups=narrow?[this.docs]:[0,1].map(n=>this.docs.filter(d=>d.group===n));
        for(const [id,v] of this.views)if(!this.docs.some(d=>d.id===id)){v.cleanup?.();this.views.delete(id)}
        area.className="ide-groups axis-"+this.layout.axis+(groups.filter(g=>g.length).length>1?" divided":"");
        area.replaceChildren();
        if(!this.docs.length){
            area.innerHTML='<div class="ide-empty">'+icon("script")+'<h2>Start working</h2>'+this.btn("new","New script")+this.btn("open","Open Dataset")+this.btn("notebook","New notebook")+'</div>';
            return;
        }
        groups.forEach((docs,no)=>{
            if(!docs.length)return;
            if(area.children.length)area.insertAdjacentHTML("beforeend",this.handle("ratio"));
            let d=docs.find(x=>x.id===s.active)||docs.find(x=>x.id===s.groups[no])||docs[0];
            if(!narrow)s.groups[no]=d.id;
            const pane=document.createElement("section");
            pane.className="ide-pane"+(d===this.doc?" focused":"");
            pane.dataset.group=no;pane.dataset.current=d.id;
            pane.innerHTML='<div class="ide-tabs"><div class="tab-strip">'+docs.map(x=>'<div class="ide-tab '+(x===d?'selected':'')+'" draggable="true" data-tab="'+esc(x.id)+'"><button data-focus="'+esc(x.id)+'" aria-pressed="'+(x===d)+'">'+icon(x.kind)+esc(x.title)+'<small data-dirty="'+esc(x.id)+'">'+(x.dirty?'●':'')+'</small></button><button title="Close '+esc(x.title)+'" data-close="'+esc(x.id)+'">'+icon("close")+'</button></div>').join("")+'</div>'+this.btn("new","","New script")+this.btn("more","","Document actions")+'</div>';
            area.append(pane);
            const old=this.views.get(d.id);
            if(old)pane.append(old.el);
            else{
                const el=document.createElement("div");el.className="doc-view";pane.append(el);
                const v={el};this.views.set(d.id,v);
                if(d.kind==="plot")examplePlot(el);
                else if(d.kind==="data"){
                    data.mount(el,d,this.scope,()=>this.change(d)).then(fn=>{
                        if(typeof fn==="function"){if(this.views.get(d.id)===v)v.cleanup=fn;else fn()}
                    }).catch(e=>el.textContent=e.message)
                }else mountEdit(el,d,this)
            }
            const tab=pane.querySelector(".selected");
            if(tab)tab.parentElement.scrollLeft=Math.max(0,tab.offsetLeft-80)
        })
    }
    activate(d,redraw=true){
        if(!d||d.float)return;
        this.state.active=d.id;this.state.groups[d.group]=d.id;
        if(redraw)this.render();
        else{
            this.host.querySelectorAll(".ide-pane").forEach(p=>p.classList.toggle("focused",p.dataset.current===d.id));
            this.tree();this.actions();this.inspect();this.output()
        }
        this.schedule()
    }
    add(d){
        const old=this.state.docs.find(x=>x.id===d.id);
        if(old){if(old.float)return this.toast("Already open in another window");return this.activate(old)}
        d.group=this.doc?.group||0;
        if(d.kind==="data"&&!this.compact&&this.docs.some(x=>x.kind==="script"||x.kind==="notebook")){
            d.group=this.docs.find(x=>x.kind==="data")?.group??(1-this.docs.find(x=>["script","notebook"].includes(x.kind)).group)
        }
        this.state.docs.push(d);this.activate(d);this.refreshCatalog()
    }
    close(d){
        if(!d)return;
        if(this.token)return this.command("back");
        if(this.jobs.has(d.id))return this.toast("Stop this job before closing its document.");
        if(d.dirty&&!confirm("Close "+d.title+" and discard unsaved changes?"))return;
        this.state.docs=this.state.docs.filter(x=>x!==d);this.figures.delete(d.id);this.info.delete(d.id);
        if(d.kind==="data")data.forgetFile(d);
        this.render();this.schedule()
    }
    inspect(){
        const d=this.doc,inf=this.info.get(d?.id);
        let body="";
        if(inf)body='<p>'+Number(inf.rows).toLocaleString()+' rows · '+inf.columns.length+' columns</p>'+inf.columns.map(x=>'<div class="field-row">'+icon("data")+esc(x)+'</div>').join("");
        else if(d){
            const text=d.text??d.cells?.map(c=>c.text).join("\n")??"";
            if(text)body='<p>'+text.split("\n").length+' lines · '+text.length+' characters</p><div class="tree-caption">Outline</div>'+
                [...text.matchAll(/^(?:def |class |function )?([\w]+)\s*(?:=|<-|\()/gm)].slice(0,100).map(m=>'<div class="field-row">'+icon("script")+esc(m[1])+'</div>').join("");
            if(d.kind==="plot")body="<p>Example series · 21 observations<br>Moving average · 3 days</p>"
        }
        this.$(".ide-inspect").innerHTML='<div class="tree-caption">Inspector<span class="spacer"></span>'+this.btn("inspector","","Hide inspector")+'</div><strong>'+esc(d?.title)+'</strong>'+body
    }
    output(){
        const d=this.doc,job=this.jobs.get(d?.id),figure=this.figures.get(d?.id);
        let content="";
        if(this.bottom==="Jobs")content=this.jobs.size?[...this.jobs.values()].map(j=>'<button data-focus="'+esc(j.doc.id)+'">'+esc(j.doc.title)+' · '+esc(j.doc.lang)+' · Running</button>').join(""):"No active jobs";
        else if(this.bottom==="History")content=this.docs.filter(x=>x.runAt).map(x=>'<button data-focus="'+esc(x.id)+'">'+esc(x.title)+' · '+esc(new Date(x.runAt).toLocaleString())+'</button>').join("")||"No runs in this workspace";
        else if(job)content="Running "+esc(d.title)+"…";
        else if(d?.runAt)content='<small>'+ (d.previous?"Previous result · ":"")+esc(new Date(d.runAt).toLocaleString())+'</small><pre>'+esc(d.output)+'</pre>'+(figure?'<img alt="Run result" src="data:image/png;base64,'+figure+'">':"");
        else content='<div class="output-hint">'+icon("output")+(d?.lang?'Run '+esc(d.title)+' with <kbd>Ctrl + Enter</kbd> to see output.':"Select a script or notebook to run code.")+'</div>';
        this.$(".ide-bottom").innerHTML='<div class="bottom-tabs">'+["Output","Jobs","History"].map(t=>'<button data-bottom="'+t+'" class="'+(this.bottom===t?"chosen":"")+'">'+t+(t==="Jobs"&&this.jobs.size?" ("+this.jobs.size+")":"")+'</button>').join("")+'<span class="spacer"></span><button data-cmd="clear">Clear</button><button data-cmd="console" title="Hide panel">'+icon("close")+'</button></div><div class="output-body">'+content+'</div>'
    }
    async run(d,cell){
        if(!d?.lang||this.jobs.has(d.id))return false;
        if(d.lang==="SQL"){this.toast("SQL runner unavailable. Save the query or choose another language.");return false}
        cell??=d.cells?.[d.cell||0];
        const input=this.views.get(d.id)?.el.querySelector("textarea:focus");
        const code=(input&&input.selectionEnd>input.selectionStart?input.value.slice(input.selectionStart,input.selectionEnd):null)??cell?.text??d.text;
        if(!code?.trim()){this.toast("Enter some code first.");return false}
        const id=uid();this.jobs.set(d.id,{doc:d,id});this.figures.delete(d.id);
        this.layout.console=true;this.bottom="Output";this.size();this.actions();this.output();
        let success=false;
        try{
            const r=await this.call("Execute",id,d.lang,code);
            success=r.isSuccess&&!r.cancelled;
            d.output=r.cancelled?"Cancellation requested. Check the engine before retrying.":[r.stdout,r.stderr].filter(Boolean).join("\n")||(success?"Completed without text output.":"Execution failed.");
            if(r.figureBase64)this.figures.set(d.id,r.figureBase64)
        }catch(e){d.output="Run failed. Check the engine connection and request size. "+e.message}
        finally{
            this.jobs.delete(d.id);d.runAt=Date.now();d.previous=false;
            if(cell){cell.output=d.output;const out=this.views.get(d.id)?.el.querySelector('[data-cell="'+CSS.escape(cell.id)+'"]');if(out)out.textContent=cell.output}
            this.output();this.actions();this.schedule()
        }
        return success
    }
    async all(d){for(const cell of d.cells||[])if(!await this.run(d,cell))break}
    find(d){
        const key=prompt("Find text");if(!key||!d)return;
        for(const t of this.views.get(d.id).el.querySelectorAll("textarea")){
            const i=t.value.toLowerCase().indexOf(key.toLowerCase());
            if(i>=0){t.focus();t.setSelectionRange(i,i+key.length);t.scrollTop=Math.max(0,t.value.slice(0,i).split("\n").length-4)*22;return}
        }
        this.toast("No match in active document")
    }
    sampleFile(d){
        data.setFile(d,new File(["day,orders\n"+orders.map((v,i)=>(i+1)+","+v).join("\n")],"orders.csv",{type:"text/csv"}))
    }
    async save(d){
        if(!d?.lang)return this.toast("Select a script or notebook");
        const book=d.kind==="notebook";
        const contents=book?JSON.stringify({nbformat:4,nbformat_minor:5,metadata:{language_info:{name:d.lang.toLowerCase()}},cells:d.cells.map(c=>({cell_type:"code",metadata:{},id:c.id,execution_count:null,source:c.text,outputs:c.output?[{output_type:"stream",name:"stdout",text:c.output}]:[]}))},null,2):d.text;
        if(typeof window.showSaveFilePicker==="function"){
            try{
                const rev=d.revision;
                const handle=await window.showSaveFilePicker({suggestedName:d.title});
                const stream=await handle.createWritable();
                await stream.write(contents);await stream.close();
                d.title=handle.name;
                if(rev===d.revision)d.dirty=false;
                this.views.get(d.id)?.el.querySelector(".ed-head span")?.replaceChildren(d.title);
                this.render();this.schedule();this.toast("Saved "+d.title);return
            }catch(e){
                if(e.name==="AbortError")return;
                if(!confirm("Could not save directly. Download a copy instead?"))return
            }
        }
        const url=URL.createObjectURL(new Blob([contents],{type:"text/plain;charset=utf-8"}));
        const a=document.createElement("a");a.href=url;a.download=d.title;a.click();setTimeout(()=>URL.revokeObjectURL(url),30000);
        this.toast("Download requested. The draft remains in recovery.")
    }
    source(){
        const picker=document.createElement("input");picker.type="file";picker.accept=".py,.r,.sql,.ipynb,.txt";
        picker.onchange=async()=>{
            try{
                const file=picker.files[0];if(!file)return;
                const text=await file.text(),d=script(file.name,text);
                d.lang=/\.r$/i.test(file.name)?"R":/\.sql$/i.test(file.name)?"SQL":"Python";
                if(/\.ipynb$/i.test(file.name)){
                    const json=JSON.parse(text);
                    if(!json.cells?.length||json.cells.some(c=>c.cell_type!=="code"))throw Error("Only all-code notebooks are supported in this editor.");
                    d.kind="notebook";delete d.text;
                    d.lang=({r:"R",python:"Python",sql:"SQL"})[json.metadata?.language_info?.name?.toLowerCase()||"python"];
                    if(!d.lang)throw Error("Unsupported notebook language");
                    d.cells=json.cells.map(c=>({id:uid(),text:Array.isArray(c.source)?c.source.join(""):String(c.source)}))
                }
                this.add(d)
            }catch(e){this.toast(e.message)}
        };picker.click()
    }
    popup(html,target){
        const p=this.$(".ide-popup");p.hidden=false;p.innerHTML=html;
        const a=target?.getBoundingClientRect();
        p.classList.toggle("palette",!a);
        p.style.left=Math.max(4,Math.min(innerWidth-p.offsetWidth-6,a?.left??(innerWidth-p.offsetWidth)/2))+"px";
        p.style.top=Math.max(4,Math.min(innerHeight-p.offsetHeight-6,a?.bottom??74))+"px";
        this.actions()
    }
    list(names){
        return names.split(" ").filter(k=>this.token?!["detach","floatGroup","history","retention","project","original"].includes(k):k!=="back").map(k=>
            '<button data-cmd="'+k+'">'+esc(labels[k])+'<span class="spacer"></span><small>'+esc(shortcuts[k])+'</small></button>').join("")
    }
    customize(){
        const t=this.state.toolbar;
        this.popup('<div class="tree-caption">Toolbar · reorder and pin actions</div>'+t.map((k,i)=>'<div class="pin-row"><span>'+esc(labels[k]||"Separator")+'</span><button data-move="'+i+'" title="Move up" '+(!i?'disabled':'')+'>↑</button><button data-remove="'+i+'" title="Remove">×</button></div>').join("")+
            '<select aria-label="Add toolbar action"><option value="">Add action…</option>'+["new","notebook","open","import","link","source","save","run","stop","split","down","detach","history","theme","rename","find","plot","sample","|"].filter(k=>k==="|"||!t.includes(k)).map(k=>'<option value="'+k+'">'+esc(labels[k]||"Separator")+'</option>').join("")+'</select><button data-cmd="defaultbar">Restore default toolbar</button>');
        this.$(".ide-popup select").onchange=e=>{if(e.target.value)t.push(e.target.value);this.render();this.schedule();this.customize()}
    }
    async command(k,b){
        const s=this.state,d=this.doc,l=this.layout;
        if(this.token&&!["run","all","stop","find","rename","save","back","console","inspector","clear","theme","split","down","join","more","undo","redo"].includes(k))return this.toast("Return to the main window to use this command.");
        this.$(".ide-popup").hidden=true;
        try{
            switch(k){
            case "open":case "import":case "link":{
                const doc=await data.pick(k,this.scope);if(doc)this.add(doc);return
            }
            case "new":return this.add(script("untitled-"+(s.docs.length+1)+".py"));
            case "source":return this.source();
            case "notebook":return this.add({kind:"notebook",id:uid(),title:"Notebook-"+(s.docs.length+1)+".ipynb",lang:"Python",cells:[{id:uid(),text:""}]});
            case "save":return this.save(d);
            case "close":return this.close(d);
            case "run":return this.run(d);
            case "all":return d?.cells?this.all(d):this.toast("Select a notebook");
            case "stop":if(this.jobs.has(d?.id))await this.call("CancelJob",this.jobs.get(d.id).id);return;
            case "clear":if(d){delete d.runAt;delete d.output;this.figures.delete(d.id)}break;
            case "find":return this.find(d);
            case "undo":case "redo":this.views.get(d?.id)?.el.querySelectorAll("textarea")[d?.cell||0]?.focus();document.execCommand(k);return;
            case "rename":if(d){const v=prompt("Document name",d.title)?.trim();if(v)d.title=v;this.views.get(d.id)?.el.querySelector(".ed-head span")?.replaceChildren(d.title)}break;
            case "files":case "tools":case "data":this.mobileTree=!this.mobileTree||this.panel!==k;this.panel=k;l.explorer=true;break;
            case "settings":{const link=document.createElement("a");link.href="settings";this.host.append(link);link.click();link.remove();return}
            case "assistant":return this.call("ToggleChat");
            case "original":location.href="./?classic";return;
            case "example":return this.add(this.docs.find(x=>x.title==="orders.py")||script("orders.py",starter));
            case "plot":return this.add(this.docs.find(x=>x.kind==="plot")||{kind:"plot",title:"Daily orders",id:uid()});
            case "sample":{
                const sample={id:"sample-orders",title:"orders.csv",storage:"open",sample:true,kind:"data"};
                this.sampleFile(sample);return this.add(sample)
            }
            case "explorer":case "console":case "inspector":if(k==="explorer"&&innerWidth<=720)this.mobileTree=!this.mobileTree;else l[k]=!l[k];break;
            case "reset":s.layout=blank();s.docs.forEach(x=>x.group=["data","plot"].includes(x.kind)?1:0);break;
            case "split":case "down":
                if(!d)return;
                l.axis=k==="split"?"x":"y";
                if(this.token&&this.docs.length===1)return;
                if(this.docs.length===1)this.add(script("untitled.py"));
                d.group=1-d.group;s.groups[d.group]=d.id;s.active=d.id;break;
            case "join":this.docs.forEach(x=>x.group=0);break;
            case "detach":case "floatGroup":if(d)return await this.detach(k==="detach"?[d]:this.docs.filter(x=>x.group===d.group));return;
            case "back":this.send("return");return;
            case "theme":return this.popup(themes.map((name,i)=>'<button data-theme-choice="'+i+'">'+(i===s.theme?icon("check"):"")+esc(name)+'</button>').join(""),b);
            case "custom":return this.customize();
            case "defaultbar":s.toolbar=[...defaults];break;
            case "more":return this.popup(this.list("rename close split down join detach floatGroup back"),b);
            case "retention":{
                const days=Number(prompt("Keep new recovery copies for how many days? (1–3650)",s.days));
                if(Number.isInteger(days)&&days>=1&&days<=3650)s.days=days;break
            }
            case "history":{
                if(this.token)return this.toast("Use recovery in the main window.");
                const entries=await recovery.history();
                return this.popup('<div class="tree-caption">Recovery · '+s.days+' days</div>'+this.list("retention")+
                    (entries.map(x=>'<button data-restore="'+esc(x.id)+'">'+esc(new Date(x.time).toLocaleString())+'</button>').join("")||'<p>No checkpoints yet.</p>'),b)
            }
            case "project":{
                if(this.token||this.windows.size||this.jobs.size)return this.toast("Return all windows and finish jobs before switching.");
                const name=prompt("Local project name. Enter Local for the default workspace.",s.project||"Local")?.trim();
                if(!name||name===(s.project||"Local"))return;
                if(!await this.persist())return this.toast("Save your drafts before leaving this project.");
                this.originalScope??=this.scope;
                this.scope=name==="Local"?this.originalScope:"local-"+this.originalScope+"|"+name;
                try{localStorage.setItem("aimran.project."+this.originalScope,name==="Local"?"":name)}catch{}
                recovery.dispose();const previous=await recovery.init(this.journal,this.scope);
                this.resetViews();this.load(previous||{...fresh(),project:name==="Local"?"":name});this.refreshCatalog();break
            }
            case "shortcuts":return this.popup(this.list(Object.keys(shortcuts).join(" ")),b);
            case "search":{
                this.popup('<input type="search" placeholder="Type a command or tool…" aria-label="Command search"><div class="matches"></div>');
                const input=this.$(".ide-popup input");
                input.oninput=()=>{
                    const match=x=>x.toLowerCase().includes(input.value.trim().toLowerCase());
                    const names=Object.keys(labels).filter(k=>match(labels[k]));
                    this.$(".matches").innerHTML=(names.length?this.list(names.join(" ")):"")+this.tools.filter(t=>match(t.label)).map(t=>this.tool(t)).join("");
                    this.actions()
                };
                input.onkeydown=e=>{if(e.key==="Enter")this.$(".matches :is(button:not(:disabled),a)")?.click()};
                input.oninput();input.focus();return
            }
            default:return
            }
            this.render();this.schedule()
        }catch(e){if(e.name!=="AbortError")this.toast(e.message)}
    }
    resetViews(){
        for(const v of this.views.values())v.cleanup?.();
        this.views.clear();this.info.clear();this.figures.clear()
    }
    bind(){
        const on=this.on;
        on(this.host,"ide-inspect",e=>{
            const id=e.target.closest(".ide-pane")?.dataset.current;
            if(id){this.info.set(id,e.detail);this.inspect()}
        });
        on(this.root,"ide-dock",()=>this.ready&&this.size());
        on(this.host,"ide-catalog",()=>this.refreshCatalog());
        on(this.host,"focusin",e=>this.focusPane(e));
        on(this.root,"pointerdown",e=>{if(!e.target.closest(".ide-popup"))this.$(".ide-popup").hidden=true});
        on(this.host,"pointerdown",e=>{
            this.focusPane(e);
            const bar=e.target.closest("[data-resize]");if(!bar)return;
            e.preventDefault();bar.setPointerCapture(e.pointerId);
            const name=bar.dataset.resize,start=this.layout[name],x=e.clientX,y=e.clientY;
            bar.onpointermove=ev=>this.resize(name,start,ev.clientX-x,ev.clientY-y);
            bar.onlostpointercapture=()=>{bar.onpointermove=null;this.schedule();this.adapt()}
        });
        on(this.host,"click",async e=>{
            const b=e.target.closest("button");if(!b)return;
            const a=b.dataset,p=this.$(".ide-popup"),s=this.state;
            if(a.menu)return this.popup(this.list(menus[a.menu]),b);
            if(a.cmd)return this.command(a.cmd,b);
            p.hidden=true;
            if(a.focus)return this.activate(this.docs.find(x=>x.id===a.focus));
            if(a.close)return this.close(this.docs.find(x=>x.id===a.close));
            if(this.token&&a.catalog)return;
            if(a.catalog)return this.add({...this.catalog.find(x=>x.id===a.catalog)});
            if(a.bottom){this.bottom=a.bottom;this.output();return}
            if(a.themeChoice!==undefined)s.theme=Number(a.themeChoice);
            else if(a.move||a.remove){
                const i=Number(a.move||a.remove),[k]=s.toolbar.splice(i,1);
                if(a.move)s.toolbar.splice(i-1,0,k);this.customize()
            }else if(a.restore){
                if(this.jobs.size||this.windows.size)return this.toast("Finish jobs and return windows first.");
                if(!confirm("Restore this checkpoint? The current session will be checkpointed first."))return;
                const older=await recovery.restore(a.restore);if(!older)return this.toast("Checkpoint unavailable");
                if(!await this.persist())return this.toast("Save your drafts before restoring an older session.");
                this.resetViews();this.load(older)
            }else return;
            this.render();this.schedule()
        });
        on(window,"keydown",e=>{
            if(!this.ready)return;
            if(e.key==="Escape"){this.$(".ide-popup").hidden=true;return}
            const tool=this.root.querySelector(".tool-route"); // It covers the documents, so only the search works there.
            if(e.target.dataset.resize&&e.key.startsWith("Arrow")){
                const k=e.target.dataset.resize;
                this.resize(k,this.layout[k],e.key==="ArrowLeft"?-12:e.key==="ArrowRight"?12:0,e.key==="ArrowUp"?-12:e.key==="ArrowDown"?12:0);
                e.preventDefault();this.schedule();return
            }
            const combo=(e.ctrlKey?"Ctrl+":"")+(e.shiftKey?"Shift+":"")+(e.altKey?"Alt+":"")+e.key;
            const k=Object.keys(shortcuts).find(x=>shortcuts[x].toLowerCase()===combo.toLowerCase());
            if(k&&(!tool||k==="search")){e.preventDefault();this.command(k)}
        });
        on(this.host,"dragstart",e=>{
            const tab=e.target.closest("[data-tab]");if(!tab)return;
            this.drag=tab.dataset.tab;e.dataTransfer.setData("text/plain",tab.textContent)
        });
        on(this.host,"dragover",e=>{
            const pane=e.target.closest(".ide-pane");if(!this.drag||!pane)return;
            e.preventDefault();const r=pane.getBoundingClientRect(),x=(e.clientX-r.x)/r.width,y=(e.clientY-r.y)/r.height;
            this.host.querySelectorAll("[data-drop]").forEach(p=>delete p.dataset.drop);
            pane.dataset.drop=e.target.closest(".ide-tabs")?"center":x<.23?"left":x>.77?"right":y<.25?"top":y>.75?"bottom":"center"
        });
        const endDrag=()=>{this.drag=null;this.host.querySelectorAll("[data-drop]").forEach(p=>delete p.dataset.drop)};
        on(this.host,"dragend",endDrag);
        on(this.host,"drop",e=>{
            const pane=e.target.closest(".ide-pane"),d=this.docs.find(x=>x.id===this.drag);
            if(!pane||!d)return;
            e.preventDefault();const zone=pane.dataset.drop;
            const other=this.docs.find(x=>x.id===pane.dataset.current);
            if(zone==="center"){
                d.group=other.group;
                const before=e.target.closest("[data-tab]")?.dataset.tab;
                if(before&&before!==d.id){
                    this.state.docs.splice(this.state.docs.indexOf(d),1);
                    this.state.docs.splice(this.state.docs.findIndex(x=>x.id===before),0,d)
                }
            }else{
                this.layout.axis=["top","bottom"].includes(zone)?"y":"x";
                d.group=["left","top"].includes(zone)?0:1;
                if(other!==d)other.group=1-d.group
            }
            endDrag();this.activate(d)
        });
        on(window,"resize",()=>{this.size();this.adapt()});
        on(document,"visibilitychange",()=>{if(document.hidden&&this.timer)this.persist()});
        on(window,"pagehide",()=>{if(this.token)this.send("return");else this.persist()});
        on(window,"beforeunload",e=>{if(this.jobs.size||this.windows.size||this.docs.some(d=>d.dirty)&&(this.timer||this.unprotected)){e.preventDefault();e.returnValue=true}});
        this.compact=innerWidth<1060
    }
    focusPane(e){
        const id=e.target.closest(".ide-pane")?.dataset.current;
        if(id&&id!==this.doc?.id)this.activate(this.docs.find(d=>d.id===id),false)
    }
    adapt(){
        const compact=innerWidth<1060||this.$(".ide-main").clientWidth<620;
        if(compact!==this.compact){this.compact=compact;this.groups()}
    }
    resize(k,start,x,y){
        const l=this.layout,r=this.$(".ide-main").getBoundingClientRect();
        if(k==="ratio")l[k]=Math.max(25,Math.min(75,start+100*(l.axis==="y"?y/r.height:x/r.width)));
        else l[k]=Math.max(k==="bottom"?82:175,Math.min(650,start+(k==="bottom"?-y:k==="right"?-x:x)));
        this.size()
    }
    async detach(docs){
        if(this.token||!docs.length)return;
        if(docs.some(d=>this.jobs.has(d.id)))return this.toast("Finish this document’s job before moving it.");
        const token=uid(),ch=new BroadcastChannel("aimran-float-"+token);
        const win=this.desktop?null:window.open("./#float="+token,"_blank","popup,width=1120,height=800");
        if(!this.desktop&&!win){ch.close();return this.toast("Popup blocked. Your documents stayed here.")}
        const entry={ch,docs,win};this.windows.set(token,entry);
        const finish=()=>{
            if(!this.windows.has(token))return;
            this.windows.delete(token);clearInterval(entry.poll);clearTimeout(entry.deadline);
            for(const d of this.state.docs)if(d.float===token)delete d.float;
            ch.postMessage({type:"close"});ch.close();
            if(this.desktop)this.call("CloseWorkspaceWindow",token).catch(()=>{});
            else win?.close();
            this.activate(docs[0])
        };
        entry.finish=finish;
        entry.deadline=setTimeout(()=>{this.toast("Window did not respond. Documents kept here.");finish()},25000);
        ch.onmessage=({data:m})=>{
            if(m.type==="ready"){
                if(docs.some(d=>!this.docs.includes(d)||this.jobs.has(d.id)))return finish();
                ch.postMessage({type:"load",scope:this.scope,state:{...this.state,docs,groups:[],active:docs[0].id,layout:{...blank(),explorer:false}},files:docs.map(d=>d.kind==="data"?data.getFile(d):null)});
            }else if(m.type==="ack"){
                if(docs.some((d,i)=>d.revision!==m.revisions[i]||!this.docs.includes(d)))return finish();
                clearTimeout(entry.deadline);
                for(const d of docs)d.float=token;
                this.render();this.schedule();ch.postMessage({type:"commit"})
            }else if(m.type==="update"||m.type==="return"){
                if(!docs.some(d=>d.float===token))return;
                for(const [i,doc] of m.docs.entries()){
                    const d=docs.find(x=>x.id===doc.id);
                    if(d){Object.assign(d,doc,{float:token});if(m.files?.[i])data.setFile(d,m.files[i])}
                }
                this.schedule();if(m.type==="return")finish()
            }
        };
        if(this.desktop&&!await this.call("OpenWorkspaceWindow",token)){finish();return this.toast("Cannot open another window.")}
        entry.poll=setInterval(async()=>{
            if(this.desktop?!await this.call("IsWorkspaceWindowOpen",token):win.closed)finish()
        },1300)
    }
    child(){
        const ch=this.channel=new BroadcastChannel("aimran-float-"+this.token);
        this.host.inert=true;
        ch.onmessage=({data:m})=>{
            if(m.type==="load"){
                this.scope=m.scope;this.state=m.state;
                this.docs.forEach((d,i)=>{if(m.files[i])data.setFile(d,m.files[i])});
                this.render();ch.postMessage({type:"ack",revisions:this.docs.map(d=>d.revision)})
            }else if(m.type==="commit"){this.ready=true;this.host.inert=false}
            else if(m.type==="close"){this.ready=false;this.host.inert=true;ch.close();if(!this.desktop)window.close()}
        };
        ch.postMessage({type:"ready"})
    }
    send(type){
        if(!this.ready||!this.token)return;
        this.channel.postMessage({type,docs:this.docs,files:type==="return"?this.docs.map(d=>d.kind==="data"?data.getFile(d):null):null})
    }
    dispose(){
        clearInterval(this.poll);if(this.timer)this.persist();this.abort.abort();clearTimeout(this.timer);clearTimeout(this.notice);
        this.channel?.close();for(const entry of this.windows.values())entry.finish();
        this.resetViews();recovery.dispose()
    }
}
