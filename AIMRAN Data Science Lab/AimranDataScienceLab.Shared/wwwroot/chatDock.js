// The chat panel's place beside the workbench, and its text box.
const key="aimran.chat", narrow=matchMedia("(max-width:900px)");
const read=()=>{try{return JSON.parse(localStorage.getItem(key))||{}}catch{return{}}};
const least=300, usual=400;
export function start(panel,bridge){return new Dock(panel,bridge)}
class Dock{
    constructor(panel,bridge){
        Object.assign(this,{panel,bridge});
        this.root=panel.closest(".aim-ide");this.abort=new AbortController();this.saved=read();
        this.child=/^#float=/.test(location.hash);
        const on=(target,type,fn)=>target.addEventListener(type,fn,{signal:this.abort.signal});
        const edge=panel.querySelector("[data-edge]");
        on(edge,"pointerdown",e=>{edge.setPointerCapture(e.pointerId);this.drag=true;e.preventDefault()});
        on(edge,"pointermove",e=>{if(this.drag)this.resize(this.root.getBoundingClientRect().right-e.clientX)});
        for(const end of ["pointerup","pointercancel"])on(edge,end,()=>{this.drag=false;this.save()});
        on(edge,"keydown",e=>{
            const step={ArrowLeft:24,ArrowRight:-24}[e.key];
            if(step){e.preventDefault();this.resize(this.width()+step);this.save()}
        });
        // The panel's contents come and go, so listen on the panel.
        on(panel,"submit",e=>{if(e.target.matches("[data-compose]")){e.preventDefault();this.send()}});
        on(panel,"keydown",e=>{
            if(e.target.matches("[data-draft]")&&e.key==="Enter"&&!e.shiftKey&&!e.isComposing){e.preventDefault();this.send()}
        });
        on(panel,"input",e=>{if(e.target.matches("[data-draft]"))this.grow()});
        on(panel,"click",e=>{const idea=e.target.closest("[data-idea]");if(idea)this.draft(idea.textContent)});
        // Follow new text, unless the person scrolled up to read.
        panel.addEventListener("scroll",e=>{const l=e.target;if(l.matches?.("[data-log]"))this.reading=l.scrollHeight-l.scrollTop-l.clientHeight>60},{signal:this.abort.signal,capture:true});
        this.watch=new MutationObserver(()=>this.follow());
        this.watch.observe(panel,{childList:true,subtree:true,characterData:true});
        on(window,"resize",()=>this.place());
    }
    get box(){return this.panel.querySelector("[data-draft]")}
    wasOpen(){return !this.child&&!!this.saved.open}
    width(){return Math.max(least,Math.min(this.saved.width||usual,Math.max(least,this.root.clientWidth*.5)))}
    resize(width){this.saved.width=Math.max(least,width);this.place()}
    save(){try{localStorage.setItem(key,JSON.stringify(this.saved))}catch{/* Private window: nothing is remembered. */}}
    place(){
        const width=this.width(),dock=this.open&&!narrow.matches?width+"px":"0px";
        this.root.style.setProperty("--dock-width",width+"px");
        this.root.style.setProperty("--dock",dock);
        this.root.dispatchEvent(new Event("ide-dock"));
    }
    show(open){
        this.open=this.saved.open=open;this.save();this.place();
        const button=this.root.querySelector(".ide-menu>[data-cmd=assistant]");
        button?.setAttribute("aria-pressed",open);
        if(open){this.follow();this.focus()}else button?.focus();
    }
    focus(){requestAnimationFrame(()=>this.box?.focus())}
    follow(){const log=this.panel.querySelector("[data-log]");if(log&&!this.reading)log.scrollTop=log.scrollHeight}
    grow(){const b=this.box;b.style.height="auto";b.style.height=b.scrollHeight+2+"px"}
    draft(text){const b=this.box;if(!b)return;b.value=text;this.grow();b.focus()}
    async send(){
        const b=this.box,text=b.value;
        if(this.sending||!text.trim())return;
        this.sending=true;
        try{if(await this.bridge.invokeMethodAsync("Send",text)&&b.value===text){b.value="";this.grow();this.reading=false;this.follow()}}
        finally{this.sending=false}
    }
    dispose(){this.abort.abort();this.watch.disconnect();this.root?.style.removeProperty("--dock")}
}
