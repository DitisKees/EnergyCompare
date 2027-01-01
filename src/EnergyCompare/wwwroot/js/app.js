"use strict";

const $ = id => document.getElementById(id);
const esc = value => String(value ?? "").replace(/[&<>"']/g, c => ({"&":"&amp;","<":"&lt;",">":"&gt;",'"':"&quot;","'":"&#39;"}[c]));
const money = v => new Intl.NumberFormat("nl-NL", {style:"currency",currency:"EUR"}).format(v);
const number = (v, digits = 1) => new Intl.NumberFormat("nl-NL", {maximumFractionDigits:digits}).format(v);
const dateLabel = s => new Intl.DateTimeFormat("nl-NL",{dateStyle:"medium",timeZone:"UTC"}).format(new Date(s + "T00:00:00Z"));
const option = (v,l) => `<option value="${esc(v)}">${esc(l)}</option>`;
const state = {meta:null, contracts:[], settings:null, taxes:[], grid:[], periods:[], selected:new Set(["rolling"]), results:[], charts:[], editor:null, comparing:false};
const by = (id, event, callback) => $(id).addEventListener(event, callback);
const fail = error => notice(error.message || "Er is een fout opgetreden.", true);
function notice(message, error=false) {
    const n=$("notice"); n.hidden=false; n.className="alert "+(error?"alert-danger":"alert-success");
    n.textContent=message;
    clearTimeout(notice.timer); notice.timer=setTimeout(()=>{n.hidden=true;}, error?14000:6500);
}
async function api(path, method="GET", data, form=false) {
    const options={method,headers:{"X-EnergyCompare":"1"}};
    if (data !== undefined) {
        if(form) options.body=data;
        else {options.headers["Content-Type"]="application/json";options.body=JSON.stringify(data);}
    }
    const response=await fetch("/api"+path,options);
    if(!response.ok){
        let msg="HTTP "+response.status;
        try { const json=await response.json(); msg=json.error||json.title||msg; } catch {}
        throw new Error(msg);
    }
    return response.status===204 || response.status===202 ? null : response.json();
}
function tab(name) {
    if(!["compare","contracts","data","settings"].includes(name)) name="compare";
    document.querySelectorAll(".view").forEach(e=>e.hidden=e.id!==name);
    document.querySelectorAll("[data-tab]").forEach(b=>{b.classList.toggle("selected",b.dataset.tab===name);b.setAttribute("aria-current",b.dataset.tab===name?"page":"false");});
    history.replaceState(null,"","#"+name);
    if(name==="data") refreshImports().catch(fail);
    if(name==="contracts") renderContracts();
    if(name==="settings") renderSettings();
}
function shiftYear(day,years) {
    const d=new Date(day+"T00:00:00Z"), oldMonth=d.getUTCMonth();
    d.setUTCFullYear(d.getUTCFullYear()+years);
    if(d.getUTCMonth()!==oldMonth) d.setUTCDate(0); // Feb 29 -> Feb 28
    return d.toISOString().slice(0,10);
}
function periodOptions() {
    const today=state.meta.today, year=Number(today.slice(0,4));
    const earliest=state.meta.first ? Math.min(Number(state.meta.first.slice(0,4)),year-2) : year-3;
    const rolling={key:"rolling",label:"Laatste 12 maanden",from:shiftYear(today,-1),toExclusive:today};
    state.periods=[rolling];
    for(let y=year-1;y>=Math.max(year-5,earliest);y--) state.periods.push({key:String(y),label:String(y),from:y+"-01-01",toExclusive:(y+1)+"-01-01"});
    $("period-options").innerHTML=state.periods.map(p=>`<label class="period-choice"><input class="form-check-input m-0" type="checkbox" value="${p.key}" ${state.selected.has(p.key)?"checked":""}>${esc(p.label)}</label>`).join("");
    $("period-options").querySelectorAll("input").forEach(c=>c.addEventListener("change",()=>{
        if(c.checked) {if(state.selected.size>=5){c.checked=false;notice("Kies maximaal vijf perioden.",true);return;} state.selected.add(c.value);}
        else state.selected.delete(c.value);
        scheduleCalculation();
    }));
    const currentImport=$("import-period").value;
    $("import-period").innerHTML=option("rolling","Laatste 12 maanden")+option("all","Maximaal 3 jaar")+state.periods.slice(1).map(p=>option(p.key,p.label)).join("");
    if([...$("import-period").options].some(o=>o.value===currentImport)) $("import-period").value=currentImport;
    const first=state.meta.first,last=state.meta.last;
    $("data-availability").textContent=first?`Opgeslagen uurdata: ${dateLabel(first)} – ${dateLabel(last)}. Volledigheid wordt per periode gecontroleerd.`:"Nog geen uurgegevens opgeslagen.";
}
function taxOptions() {
    const years=state.taxes.map(t=>t.year).sort((a,b)=>b-a);
    const currentYear=Number(state.meta.today.slice(0,4));
    for(const id of ["tax-year","grid-year","edit-tax-year"]) {
        const old=Number($(id).value);
        $(id).innerHTML=years.map(y=>option(y,y)).join("");
        $(id).value=years.includes(old)?old:years.includes(currentYear)?currentYear:years[0];
    }
}
function importDates() {
    const key=$("import-period").value;
    const p=key==="all"?{from:shiftYear(state.meta.today,-3),toExclusive:state.meta.today}:state.periods.find(p=>p.key===key)||state.periods[0];
    $("import-from").value=p.from;$("import-to").value=p.toExclusive;
    updateConsumptionLink();
}
function updateConsumptionLink() {
    $("export-consumption").href="/api/consumption.csv?from="+encodeURIComponent($("import-from").value)+"&toExclusive="+encodeURIComponent($("import-to").value);
}
async function refreshMeta() {
    state.meta=await api("/meta");
    periodOptions();
}
async function load() {
    [state.meta,state.contracts,state.settings,state.taxes,state.grid]=await Promise.all([api("/meta"),api("/contracts"),api("/settings"),api("/taxes"),api("/grid")]);
    periodOptions();taxOptions();importDates();renderContracts();renderSettings();
    tab(location.hash.slice(1)||"compare");
    await calculate();
    await refreshImports();
}
function selectedPeriods() {
    return state.periods.filter(p=>state.selected.has(p.key)).map(({from,toExclusive})=>({from,toExclusive}));
}
function progressLine(label,count,total) {
    const pct=total===0?0:Math.min(100,count/total*100);
    return `<div class="data-line"><span>${esc(label)}</span><div class="progress" role="progressbar" aria-label="${esc(label)}" aria-valuenow="${Math.round(pct)}" aria-valuemin="0" aria-valuemax="100"><div class="progress-bar ${pct<100?"partial":""}" style="width:${pct}%"></div></div><span class="${pct<100?"warn":""}">${number(count,0)} / ${number(total,0)}</span></div>`;
}
const costFields = [
    ["electricity","Elektriciteit · levering",1],["gas","Gas · levering",1],
    ["electricityTax","Energiebelasting stroom",1],["gasTax","Energiebelasting gas",1],
    ["exportCompensation","Terugleververgoeding",-1],["exportCost","Terugleverkosten",1],
    ["fixedElectricity","Vaste leveringskosten stroom",1],["fixedGas","Vaste leveringskosten gas",1],
    ["gridElectricity","Netbeheer stroom",1],["gridGas","Netbeheer gas",1],
    ["taxReduction","Vermindering energiebelasting",-1],["bonus","Welkomstbonus",-1],
    ["total","Totaal",1]
];
const colors=["#087d69","#397c99","#946bce","#bc8545","#c55858","#52714c","#6b7787","#d9669d"];
function warningBox(messages) {
    return messages.length?`<div class="callout"><ul>${messages.map(m=>`<li>${esc(m)}</li>`).join("")}</ul></div>`:"";
}
function rateName(mode){return {Fixed:"Vast",DynamicHour:"Dynamisch · uur",DynamicQuarter:"Dynamisch · kwartier",DynamicDay:"Dynamisch · dag"}[mode]||mode;}
function validTag(c) {
    if(!c.valid)return '<span class="tag bad">Onvolledig</span>';
    return c.warnings.length?'<span class="tag warn">Met aandachtspunten</span>':'<span class="tag">Berekend</span>';
}
function periodTitle(p) {return `${dateLabel(p.from)} – ${dateLabel(new Date(Date.parse(p.toExclusive+"T00:00:00Z")-86400000).toISOString().slice(0,10))}`;}
function renderResults() {
    state.charts.forEach(c=>c.destroy());state.charts=[];
    $("export-results").disabled=state.results.length===0||!state.results.some(r=>r.contracts.some(c=>c.valid));
    if(!state.results.length){$("results").innerHTML='<div class="panel empty">Geen vergelijking beschikbaar. Kies een historische periode.</div>';return;}
    $("results").innerHTML=state.results.map((r,i)=>{
        const q=r.quality, valid=r.contracts.filter(c=>c.valid), best=valid[0], ref=valid.find(c=>c.isReference);
        const fixed=valid.find(c=>{const s=state.contracts.find(x=>x.id===c.id);return s&&s.electricityMode==="Fixed"&&s.gasMode==="Fixed";});
        const stats=`<div class="stats"><div class="stat"><span>Afname</span><strong>${number(q.importKwh,0)} kWh</strong></div><div class="stat"><span>Teruglevering</span><strong>${number(q.exportKwh,0)} kWh</strong></div><div class="stat"><span>Gasverbruik</span><strong>${number(q.gasM3,0)} m³</strong></div>${best?`<div class="stat"><span>Laagste kosten · ${esc(best.name)}</span><strong class="good">${money(best.cost.total)}</strong></div>`:""}</div>`;
        const details=`<details ${q.missingHours||q.registerAdjustedHours||q.mismatchedDays||q.mismatchedMonths?"open":""}><summary>Gegevenskwaliteit</summary>
          ${progressLine("Gemeten uurrecords",q.measuredHours,q.expectedHours)}
          ${q.missingHours?progressLine("Beschikbare uren na herstel",q.availableHours,q.expectedHours):""}
          ${progressLine("Uren met minuutdata",q.hoursWithMinuteData,q.expectedHours)}
          ${progressLine("Stroom · uurprijzen",r.hourPriceCoverage,q.expectedHours)}
          ${progressLine("Stroom · kwartierprijzen",r.quarterPriceCoverage,q.expectedHours)}
          ${progressLine("Gasprijzen",r.gasPriceCoverage,q.expectedHours)}
          ${warningBox(q.issues)}
          ${q.unresolvedHours?'<p class="hint">Importeer ontbrekende gegevens via Gegevens. De totalen hierboven zijn onvolledig en de vergelijking blijft geblokkeerd.</p>':q.interpolatedHours||q.registerAdjustedHours?'<p class="hint">De vergelijking gebruikt gereconstrueerde uurwaarden; de tijdverdeling kan geschat zijn. De opgeslagen meetwaarden en P1-monitor zelf blijven ongewijzigd.</p>':""}
        </details>`;
        let table="";
        if(r.contracts.length) {
            table=`<div class="table-responsive"><table class="table"><thead><tr><th>Contract</th><th>Status</th><th class="num">Totale kosten</th><th class="num">Gem. per maand*</th><th class="num">Verschil referentie</th></tr></thead><tbody>${r.contracts.map(c=>{
                const item=state.contracts.find(x=>x.id===c.id)||{};
                const diff=ref&&c.valid?c.cost.total-ref.cost.total:null;
                return `<tr><td><strong>${esc(c.name)}</strong> ${c.isReference?'<span class="tag neutral">Huidig</span>':""}<div class="hint">${esc(rateName(item.electricityMode))} / ${esc(rateName(item.gasMode))}</div></td><td>${validTag(c)}</td><td class="num money ${c===best?"good":""}">${c.valid?money(c.cost.total):"—"}</td><td class="num">${c.valid?money(c.cost.total/r.period.annualFactor/12):"—"}</td><td class="num ${diff!==null&&diff<0?"good":diff>0?"bad":""}">${diff===null?"—":money(diff)}</td></tr>`;
            }).join("")}</tbody></table></div><p class="hint">* Gemiddelde over de naar jaarlengte omgerekende periode. Niet het maandelijkse voorschot.</p>`;
        }else table='<div class="empty">Nog geen contracten. Voeg een vast of dynamisch contract toe via Contracten.</div>';
        const notes=r.contracts.filter(c=>c.errors.length||c.warnings.length).map(c=>`<details><summary>${esc(c.name)} · aandachtspunten</summary>${warningBox([...c.errors,...c.warnings])}</details>`).join("");
        const breakdown=valid.length?`<details><summary>Volledige kostenopbouw (inclusief btw)</summary><div class="table-responsive"><table class="table"><thead><tr><th>Kostenpost</th>${valid.map(c=>`<th class="num">${esc(c.name)}</th>`).join("")}</tr></thead><tbody>${costFields.map(([key,label,sign])=>`<tr><td>${key==="total"?"<strong>Totaal</strong>":esc(label)}</td>${valid.map(c=>`<td class="num ${key==="total"?"money":""}">${money(c.cost[key]*sign)}</td>`).join("")}</tr>`).join("")}</tbody></table></div></details>`:"";
        return `<article class="panel result-panel"><div class="section-title"><h2>${esc(periodTitle(r.period))}</h2><span class="tag neutral">Historisch profiel</span></div>${stats}${details}<hr>
            ${best&&fixed&&best!==fixed?`<p class="good"><strong>${esc(best.name)}</strong> is ${money(fixed.cost.total-best.cost.total)} goedkoper dan het goedkoopste vaste contract.</p>`:""}
            ${table}${notes}${breakdown}
            ${valid.length?`<h3 class="mt-4">Maandelijkse kosten</h3><div class="chart-wrap"><canvas id="cost-chart-${i}" aria-label="Maandelijkse contractkosten" role="img"></canvas></div><p class="hint">Jaarlijkse belastingen, saldering, staffels en vaste kosten zijn toegerekend aan maanden. De bonus staat in de eerste maand.</p>`:""}
            <h3 class="mt-4">Maandelijks verbruiksprofiel</h3>
            ${q.months.length?`<div class="chart-wrap"><canvas id="usage-chart-${i}" role="img" aria-label="Maandelijkse afname, teruglevering en gas"></canvas></div><details><summary>Verbruikstabel</summary><div class="table-responsive"><table class="table"><thead><tr><th>Maand</th><th class="num">Afname kWh</th><th class="num">Teruglevering kWh</th><th class="num">Gas m³</th></tr></thead><tbody>${q.months.map(m=>`<tr><td>${esc(m.month)}</td><td class="num">${number(m.importKwh)}</td><td class="num">${number(m.exportKwh)}</td><td class="num">${number(m.gasM3)}</td></tr>`).join("")}</tbody></table></div></details>`:'<p class="hint">Geen meetgegevens voor deze periode.</p>'}
        </article>`;
    }).join("");
    if(typeof Chart!=="undefined") state.results.forEach((r,i)=>{
        const valid=r.contracts.filter(c=>c.valid), cc=$("cost-chart-"+i), uc=$("usage-chart-"+i);
        if(cc&&valid.length) {
            const labels=valid[0].months.map(m=>m.month);
            state.charts.push(new Chart(cc,{type:"line",data:{labels,datasets:valid.map((c,j)=>({label:c.name,data:c.months.map(m=>m.cost.total),borderColor:colors[j%colors.length],backgroundColor:colors[j%colors.length],tension:.18,pointRadius:2}))},options:{responsive:true,maintainAspectRatio:false,interaction:{mode:"index",intersect:false},scales:{y:{ticks:{callback:v=>money(v)}}}}}));
        }
        if(uc) {
            const m=r.quality.months;
            state.charts.push(new Chart(uc,{type:"bar",data:{labels:m.map(x=>x.month),datasets:[{label:"Afname kWh",data:m.map(x=>x.importKwh),backgroundColor:colors[0],yAxisID:"kwh"},{label:"Teruglevering kWh",data:m.map(x=>x.exportKwh),backgroundColor:colors[1],yAxisID:"kwh"},{label:"Gas m³",data:m.map(x=>x.gasM3),backgroundColor:"#bc8545",yAxisID:"gas"}]},options:{responsive:true,maintainAspectRatio:false,scales:{kwh:{position:"left",title:{display:true,text:"kWh"},beginAtZero:true},gas:{position:"right",title:{display:true,text:"m³"},beginAtZero:true,grid:{drawOnChartArea:false}}}}}));
        }
    });
}
let calculationTimer, comparePending=false;
function scheduleCalculation() {
    clearTimeout(calculationTimer);calculationTimer=setTimeout(()=>calculate().catch(fail),350);
}
async function calculate() {
    if(state.comparing){comparePending=true;return;}
    if(!state.selected.size){state.results=[];renderResults();return;}
    state.comparing=true; $("calculate").disabled=true;$("compare-status").textContent="Berekenen…";
    try{
        state.results=await api("/compare","POST",{periods:selectedPeriods(),taxYear:Number($("tax-year").value),electricityScenario:Number($("scenario-electricity").value),gasScenario:Number($("scenario-gas").value),includeBonus:$("include-bonus").checked});
        renderResults();$("compare-status").textContent="Bijgewerkt";
    }catch(error){state.results=[];renderResults();$("compare-status").textContent="Berekening mislukt";fail(error);}
    finally{state.comparing=false;$("calculate").disabled=false;if(comparePending){comparePending=false;scheduleCalculation();}}
}
function csvCell(value) {const s=String(value??"");return '"'+(/^[=+\-@]/.test(s) && typeof value==="string"?"'":"")+s.replace(/"/g,'""')+'"';}
function exportResults(){
    const headers=["Vanaf","Tot exclusief","Contract","Referentie","Status","Gemeten uren","Verwachte uren","Hersteld uit minuten","Aangevulde uren","Meterstand (aangevulde uren)","Meterstand (gecorrigeerde uurrecords)","Dagtotalen (aangevulde uren)","Maandtotalen (aangevulde uren)","Nog ontbrekende uren","Geschatte kwartieruren",...costFields.map(x=>x[1]),"Aandachtspunten"];
    const rows=[headers];
    for(const r of state.results)for(const c of r.contracts)rows.push([r.period.from,r.period.toExclusive,c.name,c.isReference?"Ja":"Nee",c.valid?"Berekend":"Onvolledig",r.quality.measuredHours,r.quality.expectedHours,r.quality.recoveredMinuteHours,r.quality.interpolatedHours,r.quality.registerDerivedHours,r.quality.registerAdjustedHours,r.quality.dailyDerivedHours,r.quality.monthlyDerivedHours,r.quality.unresolvedHours,c.estimatedQuarterHours,...costFields.map(([k,l,s])=>c.valid?Number((c.cost[k]*s).toFixed(2)):""),[...c.errors,...c.warnings].join(" | ")]);
    const csv="\uFEFF"+rows.map(r=>r.map(csvCell).join(";")).join("\r\n");
    const uri=URL.createObjectURL(new Blob([csv],{type:"text/csv;charset=utf-8"}));
    const a=document.createElement("a");a.href=uri;a.download="energiecontracten.csv";a.click();setTimeout(()=>URL.revokeObjectURL(uri),1000);
}
function renderContracts(){
    $("contract-list").innerHTML=state.contracts.length?state.contracts.map(c=>`<article class="panel contract-card"><div><h2>${esc(c.name)} ${c.isReference?'<span class="tag">Referentiecontract</span>':""}</h2><p class="hint">${esc(c.electricitySupplier||"Stroom")} · ${esc(rateName(c.electricityMode))} | ${esc(c.gasSupplier||"Gas")} · ${esc(rateName(c.gasMode))}${c.term?" · "+esc(c.term):""}</p></div><div class="actions"><button type="button" class="btn btn-outline-primary" data-edit="${c.id}">Wijzigen</button><button type="button" class="btn btn-outline-secondary" data-clone="${c.id}">Dupliceren</button><button type="button" class="btn btn-outline-danger" data-delete="${c.id}">Verwijderen</button></div></article>`).join(""):'<div class="panel empty">Voeg je huidige contract toe als referentie en daarna de offertes die je wilt vergelijken.</div>';
    $("contract-list").querySelectorAll("[data-edit]").forEach(b=>b.onclick=()=>editor(state.contracts.find(c=>c.id===Number(b.dataset.edit))));
    $("contract-list").querySelectorAll("[data-clone]").forEach(b=>b.onclick=()=>{const c=structuredClone(state.contracts.find(c=>c.id===Number(b.dataset.clone)));c.id=0;c.name+=" (kopie)";c.isReference=false;editor(c);});
    $("contract-list").querySelectorAll("[data-delete]").forEach(b=>b.onclick=async()=>{if(confirm("Dit contract verwijderen?"))try{await api("/contracts/"+b.dataset.delete,"DELETE");await refreshContracts();notice("Contract verwijderd.");}catch(e){fail(e);}});
    $("combine-panel").hidden=state.contracts.length<2;
    const opts=state.contracts.map(c=>option(c.id,c.name)).join("");$("combine-elec").innerHTML=opts;$("combine-gas").innerHTML=opts;
}
async function refreshContracts(){state.contracts=await api("/contracts");renderContracts();scheduleCalculation();}
function defaultContract(){return {id:0,name:"",electricitySupplier:"",gasSupplier:"",term:"",notes:"",isReference:false,electricityMode:"Fixed",gasMode:"Fixed",dualRate:false,electricityRate:"",lowElectricityRate:"",gasRate:"",electricityBasis:"AllIn",gasBasis:"AllIn",quoteTaxYear:Number($("tax-year").value)||2027,electricityMarkup:0,gasMarkup:0,exportMode:"Fixed",exportRate:0,exportMarkup:0,exportMultiplier:1,electricityMonthlyFee:0,gasMonthlyFee:0,exportCostPerKwh:0,exportAnnualFee:0,feedInTiers:[],electricityBonus:0,gasBonus:0,nettingAllocation:"Proportional",fixedCommercialNetting:true};}
const enumBasis=[["AllIn","Inclusief btw en energiebelasting"],["IncludingVat","Inclusief btw, excl. energiebelasting"],["ExcludingVatAndTax","Exclusief btw en energiebelasting"]];
function field(c,k,label,type="number",extra=""){
    const isNumber=type==="number";
    return `<div data-wrap="${k}"><label class="form-label" for="f-${k}">${esc(label)}</label><input id="f-${k}" data-field="${k}" class="form-control" type="${type}" value="${esc(c[k])}" ${isNumber?'step="any"':""} ${extra}></div>`;
}
function selectField(c,k,label,opts){return `<div data-wrap="${k}"><label class="form-label" for="f-${k}">${esc(label)}</label><select data-field="${k}" id="f-${k}" class="form-select">${opts.map(([v,l])=>`<option value="${esc(v)}" ${String(c[k])===String(v)?"selected":""}>${esc(l)}</option>`).join("")}</select></div>`;}
function checkField(c,k,label){return `<div data-wrap="${k}"><label class="switch-label"><input class="form-check-input" data-field="${k}" id="f-${k}" type="checkbox" ${c[k]?"checked":""}> ${esc(label)}</label></div>`;}
function editor(input){
    tab("contracts");
    const c=Object.assign(defaultContract(),structuredClone(input||{}));
    state.editor=c;
    const node=$("contract-editor");node.hidden=false;
    const providers=["ANWB Energie","Tibber","Zonneplan","Frank Energie","Budget Energie","EnergyZero","Eneco","Essent","Vattenfall","Greenchoice"];
    node.innerHTML=`<div class="section-title"><h2>${c.id?"Contract wijzigen":"Contract toevoegen"}</h2><button class="btn btn-outline-secondary btn-sm" id="cancel-editor" type="button">Sluiten</button></div>
        <form id="contract-form">
        ${!c.id?`<div class="actions mb-3"><label for="profile">Startprofiel</label><select id="profile" class="form-select compact"><option value="">Handmatig</option><option value="fixed">Vast contract</option><option value="hour">Dynamisch uurcontract</option><option value="quarter">Dynamisch kwartiercontract</option>${providers.map(p=>option(p,p+" – leveranciersnaam")).join("")}</select><span class="hint">Geen actuele tarieven gegarandeerd; controleer elke offerte.</span></div>`:""}
        <div class="form-grid">${field(c,"name","Naam contract","text","required maxlength=120")}${field(c,"electricitySupplier","Stroomleverancier","text","maxlength=120")}${field(c,"gasSupplier","Gasleverancier","text","maxlength=120")}${field(c,"term","Looptijd / offertedatum","text","maxlength=120")}${selectField(c,"quoteTaxYear","Belastingjaar van opgegeven tarieven",state.taxes.map(t=>[t.year,t.year]))}${checkField(c,"isReference","Huidig contract als referentie")}</div>
        <div class="editor-section"><h3>Elektriciteit</h3><div class="form-grid">${selectField(c,"electricityMode","Tariefvorm",[["Fixed","Vast"],["DynamicHour","Dynamisch per uur"],["DynamicQuarter","Dynamisch per kwartier"]])}${selectField(c,"electricityBasis","Opgegeven stroomtarief",enumBasis)}${field(c,"electricityRate","Normaal / enkeltarief · €/kWh")}${checkField(c,"dualRate","Apart daltarief")}${field(c,"lowElectricityRate","Daltarief · €/kWh")}${field(c,"electricityMarkup","Inkoopopslag excl. btw/belasting · €/kWh")}${field(c,"electricityMonthlyFee","Vaste leveringskosten incl. btw · €/maand","number","min=0 required")}${field(c,"electricityBonus","Stroombonus / gezamenlijke bonus · €","number","min=0 required")}</div></div>
        <div class="editor-section"><h3>Gas</h3><div class="form-grid">${selectField(c,"gasMode","Tariefvorm",[["Fixed","Vast"],["DynamicDay","Dynamisch per gasdag"]])}${selectField(c,"gasBasis","Opgegeven gastarief",enumBasis)}${field(c,"gasRate","Vast gastarief · €/m³")}${field(c,"gasMarkup","Inkoopopslag excl. btw/belasting · €/m³")}${field(c,"gasMonthlyFee","Vaste leveringskosten incl. btw · €/maand","number","min=0 required")}${field(c,"gasBonus","Gasbonus · €","number","min=0 required")}</div></div>
        <div class="editor-section"><h3>Teruglevering</h3><div class="form-grid">${selectField(c,"exportMode","Vergoeding",[["Fixed","Vast bedrag per kWh"],["MarketMinusFee","Marktprijs minus verkoopopslag"],["None","Geen vergoeding"]])}${field(c,"exportRate","Uitbetaalde vergoeding · €/kWh")}${field(c,"exportMarkup","Verkoopopslag · €/kWh (afgetrokken)")}${field(c,"exportMultiplier","Marktprijsfactor (1 of 1,21 volgens contract)","number","min=0 max=2")}${field(c,"exportCostPerKwh","Terugleverkosten · €/kWh","number","min=0 required")}${field(c,"exportAnnualFee","Vaste terugleverkosten · €/jaar","number","min=0 required")}</div>
        <h3 class="mt-3">Terugleverstaffels</h3><p class="hint">Vul de ondergrenzen in kWh per jaar en het totale jaarlijkse bedrag inclusief btw in. De hoogste passende staffel geldt; bedragen worden niet opgeteld.</p><div id="tiers"></div><button class="btn btn-outline-secondary btn-sm mt-2" id="add-tier" type="button">+ Staffel</button></div>
        <div class="editor-section"><h3>Saldering (uitsluitend vóór 2027)</h3><div class="form-grid">${checkField(c,"fixedCommercialNetting","Levering op vast kWh-tarief jaarlijks salderen; overschot ontvangt terugleververgoeding")}${selectField(c,"nettingAllocation","Toerekening bij dubbeltarief",[["Proportional","Naar verhouding"],["HighFirst","Eerst normaal"],["LowFirst","Eerst dal"]])}</div><p class="hint">Dynamische contracten rekenen teruglevering af per interval en salderen energiebelasting apart; verifieer handelsvoorwaarden.</p>
        <label class="form-label mt-3" for="f-notes">Notities / offertevoorwaarden</label><textarea class="form-control" id="f-notes" data-field="notes" rows="3" maxlength="5000">${esc(c.notes)}</textarea></div>
        <div class="actions"><button class="btn btn-primary" type="submit">Contract opslaan</button><button class="btn btn-outline-secondary" id="cancel-editor-bottom" type="button">Annuleren</button></div>
        </form>`;
    const close=()=>{node.hidden=true;state.editor=null;};
    $("cancel-editor").onclick=close;$("cancel-editor-bottom").onclick=close;
    $("add-tier").onclick=()=>addTier({fromKwh:0,annualFee:0});
    c.feedInTiers.forEach(addTier);
    for(const id of ["f-electricityMode","f-gasMode","f-dualRate","f-exportMode"])$(id).onchange=visibility;
    if($("profile")) $("profile").onchange=()=>{
        let p=$("profile").value;
        if(p==="fixed"||p==="hour"||p==="quarter"){
            $("f-electricityMode").value=p==="fixed"?"Fixed":p==="hour"?"DynamicHour":"DynamicQuarter";
            $("f-gasMode").value=p==="fixed"?"Fixed":"DynamicDay";
            $("f-exportMode").value=p==="fixed"?"Fixed":"MarketMinusFee";
        }else if(p){$("f-name").value=p;$("f-electricitySupplier").value=p;$("f-gasSupplier").value=p;}
        visibility();
    };
    visibility();
    $("contract-form").onsubmit=async ev=>{
        ev.preventDefault();
        const body=structuredClone(c);
        node.querySelectorAll("[data-field]").forEach(e=>{
            const key=e.dataset.field;
            body[key]=e.type==="checkbox"?e.checked:e.type==="number"||key==="quoteTaxYear"?Number(e.value):e.value;
        });
        body.feedInTiers=[...$("tiers").querySelectorAll(".tier-row")].map(r=>({fromKwh:Number(r.querySelector("[data-limit]").value),annualFee:Number(r.querySelector("[data-fee]").value)}));
        try{await api("/contracts"+(c.id?"/"+c.id:""),c.id?"PUT":"POST",body);close();await refreshContracts();notice("Contract opgeslagen.");}catch(e){fail(e);}
    };
    node.scrollIntoView({block:"start",behavior:"smooth"});
}
function visibility(){
    const fixed=$("f-electricityMode").value==="Fixed", gasFixed=$("f-gasMode").value==="Fixed", dual=$("f-dualRate").checked, exportMode=$("f-exportMode").value;
    const set=(key,show,required=false)=>{const e=$("f-"+key);e.closest("[data-wrap]").hidden=!show;e.required=show&&required;};
    set("electricityBasis",fixed);set("electricityRate",fixed,true);set("dualRate",fixed);set("lowElectricityRate",fixed&&dual,true);set("electricityMarkup",!fixed,true);
    set("gasBasis",gasFixed);set("gasRate",gasFixed,true);set("gasMarkup",!gasFixed,true);
    set("exportRate",exportMode==="Fixed",true);set("exportMarkup",exportMode==="MarketMinusFee",true);set("exportMultiplier",exportMode==="MarketMinusFee",true);
    set("nettingAllocation",fixed&&dual);set("fixedCommercialNetting",fixed);
}
function addTier(tier){
    const row=document.createElement("div");row.className="tier-row";
    row.innerHTML=`<label class="form-label">Vanaf kWh/jaar<input class="form-control" data-limit type="number" step="any" min="0" value="${esc(tier.fromKwh)}" required></label><label class="form-label">€/jaar incl. btw<input class="form-control" data-fee type="number" step="any" min="0" value="${esc(tier.annualFee)}" required></label><button type="button" class="btn btn-outline-danger mb-2">Verwijder</button>`;
    row.querySelector("button").onclick=()=>row.remove();$("tiers").append(row);
}
const taxInputs=[["vat","Btw (%)"],["electricityFirst","Stroom 0–10.000 kWh · €/kWh"],["electricitySecond","Stroom 10.000–50.000 kWh · €/kWh"],["electricityThird","Stroom 50.000–10 mln kWh · €/kWh"],["electricityFourth","Stroom >10 mln kWh · €/kWh"],["gasFirst","Gas 0–170.000 m³ · €/m³"],["gasSecond","Gas 170.000–1 mln m³ · €/m³"],["gasThird","Gas 1–10 mln m³ · €/m³"],["gasFourth","Gas >10 mln m³ · €/m³"],["reduction","Vermindering energiebelasting · €/jaar"]];
function renderSettings(){
    if(!state.settings)return;
    const s=state.settings;$("p1-url").value=s.p1BaseUrl;$("timestamp-end").checked=s.timestampIsEnd;$("auto-sync").checked=s.automaticSync;$("market-source").value=s.marketSource;$("token-field").hidden=s.marketSource!=="ENTSO-E";$("entsoe-token").value="";$("clear-token").checked=false;
    $("token-hint").textContent=s.hasEntsoeToken?"Token opgeslagen. Laat leeg om te behouden.":"Nog geen token opgeslagen.";
    taxOptions();renderGrid();renderTax();
}
function renderGrid(){
    const year=Number($("grid-year").value), f=state.grid.find(x=>x.year===year);
    $("grid-elec").value=f?.electricityAnnual??"";$("grid-gas").value=f?.gasAnnual??"";
}
function renderTax(){
    const year=Number($("edit-tax-year").value), t=state.taxes.find(x=>x.year===year)||{year,vat:.21};
    $("tax-source").textContent=t.source||"Voer de officiële tarieven voor dit jaar in.";
    $("tax-fields").innerHTML=taxInputs.map(([k,label])=>`<div><label class="form-label" for="tax-${k}">${esc(label)}</label><input class="form-control" id="tax-${k}" type="number" step="any" min="0" required value="${esc(k==="vat"?(t[k]??.21)*100:t[k]??"")}"></div>`).join("");
    $("tax-netting").checked=!!t.netMetering;$("tax-netting").disabled=year>=2027;
}
const runNames={P1:"P1-monitor",Prices:"Marktprijzen",Automatic:"Automatisch",CSV:"CSV"},statuses={Queued:"In wachtrij",Running:"Bezig",Completed:"Afgerond",Partial:"Gedeeltelijk",Failed:"Mislukt",Interrupted:"Onderbroken"};
let previouslyActive=false;
async function refreshImports(){
    if(!state.meta)return;
    const runs=await api("/imports");
    const active=runs.some(r=>["Queued","Running"].includes(r.status));
    $("import-form").querySelectorAll("[data-import]").forEach(b=>b.disabled=active);
    $("csv-form").querySelector("button").disabled=active;
    $("import-history").innerHTML=runs.length?runs.map(r=>`<div class="import-row"><div class="section-title"><strong>${esc(runNames[r.kind]||r.kind)} <span class="hint">${esc(r.from)} – ${esc(r.toExclusive)} (excl.)</span></strong><span class="tag ${r.status==="Failed"?"bad":r.status==="Partial"||r.status==="Interrupted"?"warn":"neutral"}">${esc(statuses[r.status]||r.status)}</span></div>${r.total>0?progressLine("Voortgang",r.completed,r.total):""}<p class="hint">${number(r.records,0)} records · ${esc(r.message||"")}</p></div>`).join(""):'<p class="hint">Nog geen imports uitgevoerd.</p>';
    if(previouslyActive&&!active){await refreshMeta();scheduleCalculation();}
    previouslyActive=active;
}
document.querySelectorAll("[data-tab]").forEach(b=>b.addEventListener("click",()=>tab(b.dataset.tab)));
by("new-contract","click",()=>editor());
by("new-contract-top","click",()=>editor());
by("calculate","click",()=>calculate().catch(fail));
by("export-results","click",exportResults);
by("tax-year","change",scheduleCalculation);
by("include-bonus","change",scheduleCalculation);
for(const id of ["scenario-electricity","scenario-gas"])by(id,"input",()=>{$(id+"-value").textContent=Number($(id).value)>0?"+"+$(id).value+"%":$(id).value+"%";scheduleCalculation();});
by("reset-scenario","click",()=>{for(const id of ["scenario-electricity","scenario-gas"]){$(id).value=0;$(id+"-value").textContent="0%";}scheduleCalculation();});
by("combine-form","submit",async e=>{e.preventDefault();try{await api("/contracts/combine","POST",{electricityContractId:Number($("combine-elec").value),gasContractId:Number($("combine-gas").value),name:$("combine-name").value});$("combine-name").value="";await refreshContracts();notice("Gecombineerd contract toegevoegd.");}catch(error){fail(error);}});
by("import-period","change",importDates);
by("import-from","change",updateConsumptionLink);by("import-to","change",updateConsumptionLink);
by("import-form","submit",async e=>{e.preventDefault();try{await api("/imports","POST",{kind:e.submitter?.dataset.import||"Both",from:$("import-from").value,toExclusive:$("import-to").value});notice("Import ingepland.");await refreshImports();}catch(error){fail(error);}});
by("refresh-imports","click",()=>refreshImports().catch(fail));
by("csv-form","submit",async e=>{e.preventDefault();try{const r=await api("/prices/csv","POST",new FormData(e.target),true);e.target.reset();notice(r.count+" prijzen geïmporteerd.");await refreshImports();scheduleCalculation();}catch(error){fail(error);}});
by("market-source","change",()=>{$("token-field").hidden=$("market-source").value!=="ENTSO-E";});
by("settings-form","submit",async e=>{e.preventDefault();try{await api("/settings","PUT",{p1BaseUrl:$("p1-url").value,timestampIsEnd:$("timestamp-end").checked,automaticSync:$("auto-sync").checked,marketSource:$("market-source").value,entsoeToken:$("clear-token").checked?"":$("entsoe-token").value||null});state.settings=await api("/settings");renderSettings();notice("Instellingen opgeslagen.");}catch(error){fail(error);}});
by("clear-consumption","click",async()=>{if(!confirm("Alle lokaal geïmporteerde meetgegevens wissen? De P1-monitor zelf wordt niet gewijzigd."))return;try{await api("/consumption","DELETE");await refreshMeta();scheduleCalculation();notice("Meetcache gewist.");}catch(error){fail(error);}});
by("grid-year","change",renderGrid);
by("grid-form","submit",async e=>{e.preventDefault();const year=Number($("grid-year").value);try{await api("/grid/"+year,"PUT",{year,electricityAnnual:Number($("grid-elec").value),gasAnnual:Number($("grid-gas").value)});state.grid=await api("/grid");notice("Netbeheerkosten opgeslagen.");scheduleCalculation();}catch(error){fail(error);}});
by("edit-tax-year","change",renderTax);
by("add-tax-year","click",()=>{const year=Number(prompt("Nieuw belastingjaar:",Number(state.meta.today.slice(0,4))+1));if(!Number.isInteger(year)||year<2022||year>2100||state.taxes.some(t=>t.year===year)){notice("Kies een nieuw geldig jaar.",true);return;}const opt=document.createElement("option");opt.value=year;opt.textContent=year;$("edit-tax-year").append(opt);$("edit-tax-year").value=year;renderTax();});
by("tax-form","submit",async e=>{e.preventDefault();const year=Number($("edit-tax-year").value),t={year,source:"Handmatig ingevoerd",netMetering:$("tax-netting").checked};taxInputs.forEach(([k])=>t[k]=Number($("tax-"+k).value)/(k==="vat"?100:1));try{await api("/taxes/"+year,"PUT",t);state.taxes=await api("/taxes");taxOptions();$("edit-tax-year").value=year;renderTax();notice("Belastingtarieven opgeslagen.");scheduleCalculation();}catch(error){fail(error);}});
load().catch(fail);
setInterval(()=>{if(!document.hidden)refreshImports().catch(()=>{});},3500);
