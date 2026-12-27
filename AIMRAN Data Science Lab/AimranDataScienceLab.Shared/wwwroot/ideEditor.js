// Text is always escaped before syntax decoration. The textarea owns input, IME and undo.
export const esc = value => String(value ?? "").replace(/[&<>"']/g, c =>
    ({"&":"&amp;","<":"&lt;",">":"&gt;",'"':"&quot;","'":"&#39;"})[c]);
const token = /(#.*|-- .*)|("(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])*')|\b(from|import|as|for|in|if|else|elif|return|while|def|lambda|class|with|try|except|True|False|None|function|library|SELECT|FROM|WHERE|LIMIT|ORDER BY|AND|GROUP BY)\b|\b(\d+(?:\.\d+)?)\b|([a-zA-Z_]\w*)(?=\s*\()|([=+*/<>%-]+)/g;
function highlight(text) {
    if(text.length>300000) return esc(text);
    let html="", last=0;
    for(const m of text.matchAll(token)){
        html+=esc(text.slice(last,m.index))+'<span class="tok'+m.findIndex((s,i)=>i>0&&s!==undefined)+'">'+esc(m[0])+'</span>';
        last=m.index+m[0].length;
    }
    return html+esc(text.slice(last));
}
export function mountEdit(host,doc,api){
    const book=doc.kind==="notebook";
    host.innerHTML='<div class="ed-head"><span>'+esc(doc.title)+'</span><span>›</span><select aria-label="Language">'+
        ["Python","R","SQL"].map(x=>'<option '+(doc.lang===x?"selected":"")+'>'+x+'</option>').join("")+
        '</select><span class="spacer"></span>'+(book?'<button data-action="cell">+ Code cell</button><button data-action="all">Run all</button>':'<button data-action="find">Find</button>')+'</div><div class="'+(book?'cell-list':'script-area')+'"></div>';
    host.querySelector('select').onchange=e=>{doc.lang=e.target.value;edit()};
    function edit(){doc.dirty=true;api.change(doc)}
    function redraw(){
        const body=host.lastElementChild;
        body.replaceChildren();
        for(const [index,model] of (book?doc.cells:[doc]).entries()){
            const box=document.createElement('div');
            box.className="source";
            if(book){
                box.innerHTML='<div class="cell-actions"><span>['+(index+1)+']</span><button title="Run cell">▷ Run</button><button title="Delete cell" '+(doc.cells.length===1?'disabled':'')+'>Delete</button></div>';
                box.querySelector("button").onclick=()=>api.run(doc,model);
                box.querySelectorAll('button')[1].onclick=()=>{
                    if(model.text && !confirm("Delete this cell and its output?"))return;
                    doc.cells.splice(index,1);doc.cell=0;edit();redraw()
                };
            }
            box.insertAdjacentHTML('beforeend','<div class="edit-plane"><div class="numbers" aria-hidden="true"></div><pre class="paint" aria-hidden="true"></pre><textarea autocomplete="off" autocapitalize="off" wrap="off" aria-label="'+esc(doc.title)+(book?' cell '+(index+1):' source')+'" spellcheck="false"></textarea></div>');
            body.append(box);
            const input=box.querySelector("textarea"),paint=box.querySelector(".paint"),nums=box.querySelector(".numbers");
            if(book){
                const out=document.createElement('pre');out.className="cell-result";out.dataset.cell=model.id;
                out.textContent=model.output||"";box.append(out);
            }
            input.value=model.text??"";
            function draw(){
                const lines=input.value.split('\n').length;
                if(book)input.parentElement.style.height=Math.min(480,Math.max(100,lines*22+32))+'px';
                paint.innerHTML=highlight(input.value)+'\n';
                nums.textContent=Array.from({length:lines},(_,i)=>i+1).join("\n");
            }
            const position=()=>{
                model.cursor=input.selectionStart;
                if(book)doc.cell=index;
                const part=input.value.slice(0,model.cursor).split("\n");
                api.pos(part.length,part.at(-1).length+1);api.schedule()
            };
            input.oninput=()=>{model.text=input.value;draw();edit();position()};
            input.onfocus=input.onkeyup=input.onclick=position;
            input.onkeydown=e=>{
                if(e.key==="Tab"&&!e.shiftKey&&!e.ctrlKey&&!e.altKey){
                    e.preventDefault();document.execCommand("insertText",false,"    ");
                }
                if(e.key==='Escape')host.querySelector("select").focus();
            };
            function scroll(){
                nums.scrollTop=paint.scrollTop=model.scroll=input.scrollTop;
                paint.scrollLeft=model.xScroll=input.scrollLeft;
            }
            input.onscroll=()=>{scroll();api.schedule()};
            draw();
            input.setSelectionRange(model.cursor||0,model.cursor||0);
            requestAnimationFrame(()=>{input.scrollTop=model.scroll||0;input.scrollLeft=model.xScroll||0;scroll()});
        }
    }
    redraw();
    host.onclick=e=>{
        const a=e.target.closest("button")?.dataset.action;
        if(a==="cell"){doc.cells.push({id:crypto.randomUUID(),text:""});edit();redraw();host.querySelectorAll('textarea')[doc.cells.length-1].focus()}
        if(a==="all")api.all(doc);
        if(a==="find")api.find(doc);
    }
}
export const starter = [
    '# Daily orders · example analysis',
    'from statistics import mean',
    '',
    'orders = [',
    '    184, 210, 198, 243, 232, 260, 295,',
    '    267, 291, 316, 304, 342, 328, 368,',
    '    356, 379, 407, 390, 431, 447, 462',
    ']',
    '',
    'def rolling_average(values, window=3):',
    '    """Return a moving average by day."""',
    '    return [',
    '        round(mean(values[i-window:i]), 1)',
    '        for i in range(window, len(values) + 1)',
    '    ]',
    '',
    'trend = rolling_average(orders)',
    'print(f"Total orders: {sum(orders):,}")',
    'print(f"Latest average: {trend[-1]}")'
].join('\n');
export const orders=starter.split('[')[1].split(']')[0].split(',').map(Number);
export function examplePlot(host){
    const average=orders.map((n,i)=>orders.slice(Math.max(0,i-2),i+1).reduce((a,b)=>a+b)/Math.min(3,i+1));
    const x=i=>45+i*21.3,y=n=>245-n*.43;
    const line=a=>a.map((v,i)=>(i?"L":"M")+x(i)+" "+y(v)).join(' ');
    host.innerHTML='<div class="plot-body"><div class="plot-label">EXAMPLE   /   21 DAYS</div><h2>Daily orders</h2><div class="legend"><span>● &nbsp;Orders</span><span>● &nbsp;3-day average</span></div><svg viewBox="0 0 490 285" role="img" aria-label="Daily orders line chart. 184 on day one, 462 on day 21.">'+
        '<defs><linearGradient id="under" x2="0" y2="1"><stop stop-color="var(--accent)" stop-opacity=".25"/><stop offset="1" stop-color="var(--accent)" stop-opacity=".01"/></linearGradient></defs>'+
        [0,100,200,300,400,500].map(n=>'<path d="M45 '+y(n)+'H473" stroke="var(--line)"/><text x="5" y="'+(y(n)+4)+'">'+n+'</text>').join('')+
        [0,4,8,12,16,20].map(i=>'<text text-anchor="middle" x="'+x(i)+'" y="269">'+(i+1)+'</text>').join('')+
        '<path d="'+line(orders)+'V245 H45Z" fill="url(#under)"/><path d="'+line(orders)+'" stroke="var(--accent)" stroke-width="2.4" fill="none"/><path d="'+line(average)+'" stroke="var(--gold)" stroke-width="2" stroke-dasharray="5 4" fill="none"/>'+
        orders.map((n,i)=>'<circle cx="'+x(i)+'" cy="'+y(n)+'" r="3.1" fill="var(--panel)" stroke="var(--accent)" stroke-width="2"><title>Day '+(i+1)+' · '+n+' orders</title></circle>').join('')+
        '</svg><div class="plot-stats">'+[['Total',orders.reduce((a,b)=>a+b).toLocaleString()],['Daily mean',Math.round(orders.reduce((a,b)=>a+b)/orders.length)],['Peak',Math.max(...orders)]].map(([key,val])=>'<div>'+key+'<strong>'+val+'</strong></div>').join("")+'</div><button data-cmd="sample">View example CSV →</button></div>';
}
