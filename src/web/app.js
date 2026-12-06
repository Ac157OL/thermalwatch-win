"use strict";
const $ = id => document.getElementById(id);
const names = {cpu:"CPU",gpu:"GPU",storage:"硬盘",battery:"电池",board:"主板",fan:"风扇",memory:"内存",system:"系统",other:"其他"};
const states = {running:"采集运行中",starting:"正在扫描",paused:"采集已暂停",stale:"数据已停止更新",error:"采集失败"};
const kinds = {temperature:"持续高温",rise:"异常温升",missing:"读数中断",smart:"磁盘 SMART 警告",throttle:"热降频"};
const alertKind = alert => alert.kind === "temperature" && alert.severity === 2 ? "严重高温" : kinds[alert.kind];
const session = document.querySelector('meta[name="monitor-token"]').content;
const numeric = ["interval","rawDays","aggregateDays","alertDays"];
const ruleKeys = ["warn","critical","warnSeconds","criticalSeconds","hysteresis","cooldownSeconds","risePerMinute"];
const defaults = {warnSeconds:30,criticalSeconds:10,hysteresis:3,cooldownSeconds:300};
const graphs = new Map();
const overviewSpan = 10*60*1000;
let snapshot, settings, selectedRule, draft, plotted, tab = "overview", pollId, historyRequest = 0;
let recordedSensors = [], dailyRequest = 0, pollRequest = 0;
let incident, incidentPlots = [];
function element(tag, value, cls) {
  const item = document.createElement(tag);
  if (value !== undefined) item.textContent = value;
  if (cls) item.className = cls;
  return item;
}
async function api(path, method = "GET", data) {
  const options = {method, signal:AbortSignal.timeout(path === "/api/inventory" ? 29000 : 6000)};
  if (method !== "GET") {
    options.headers = {"X-Monitor-Token":session,"Content-Type":"application/json"};
    if (data !== undefined) options.body = JSON.stringify(data);
  }
  const response = await fetch(path, options);
  if (!response.ok) {
    const body = await response.json().catch(() => ({}));
    throw new Error(body.error || body.detail || "请求失败 (" + response.status + ")");
  }
  return response.status === 204 ? null : response.json();
}
const number = value => value == null ? "—" : Number(value).toLocaleString("zh-CN",{maximumFractionDigits:2});
const date = value => value == null ? "—" : new Date(value).toLocaleString("zh-CN",{hour12:false});
const quality = {available:"可用",unavailable:"不可用",stale:"已停止更新"};
function label(s) { return s.device + " / " + s.name; }
function options(select, values, empty) {
  const previous = select.value;
  select.replaceChildren();
  if (!values.length && empty) select.add(new Option(empty,""));
  for (const [value, title] of values) select.add(new Option(title,value));
  if ([...select.options].some(o => o.value === previous)) select.value = previous;
}
function updateSelectors() {
  const sensors = historyCatalog();
  const signature = sensors.map(s => [s.id,s.name,s.device,s.status,s.historical].join(":")).join("|");
  if (updateSelectors.signature === signature) return;
  updateSelectors.signature = signature;
  const groups = new Set(sensors.map(s => s.category));
  options($("history-category"), [["","全部"],...Object.entries(names).filter(([id])=>groups.has(id))]);
  historySensors();
  if (!draft) ruleSensors();
}
function historyCatalog() {
  const sensors = new Map(recordedSensors.map(s => [s.id,{...s, historical:true}]));
  for (const s of snapshot?.sensors || []) if (!s.id.startsWith("coverage/")) sensors.set(s.id,s);
  return [...sensors.values()];
}
async function openHistory() {
  try {
    recordedSensors = await api("/api/history/sensors");
    updateSelectors();
  } catch { /* Live sensors remain available for history queries. */ }
  if (tab === "history") loadHistory();
}
function historySensors() {
  const category = $("history-category").value;
  const selected = historyCatalog().filter(s => !category || s.category === category);
  const order = s => s.type === "temperature" ? (s.status === "available" ? 0 : 1) : 2;
  selected.sort((a,b) => order(a)-order(b));
  options($("history-sensor"), selected.map(s => [s.id,label(s)+(s.historical ? " · 仅历史" : "")]),"暂无传感器");
}
function ruleSensors() {
  const sensors = (snapshot?.sensors || []).filter(s => s.type === "temperature" && !s.id.startsWith("coverage/"));
  const list = new Map(sensors.map(s => [s.id,label(s)]));
  for (const id of Object.keys(draft?.rules || {})) if (!list.has(id)) list.set(id,id + " · 当前未发现");
  options($("rule-sensor"), [...list],"暂无温度传感器");
  renderRule();
}
function overviewSeries(sensor, timestamp) {
  const id = sensor.id;
  const cutoff = timestamp - overviewSpan;
  let series = graphs.get(id);
  if (!series) {
    series = {points:[], seeded:false, retryAt:0};
    graphs.set(id,series);
  }
  if (!series.seeded && Date.now() >= series.retryAt && !series.loading) {
    series.loading = true;
    const query = new URLSearchParams({sensorId:id,from:Math.max(0,cutoff),to:timestamp});
    api("/api/history?"+query).then(({points}) => {
      const combined = new Map(points.map(point=>[point.time,point]));
      for (const point of series.points) combined.set(point.time,point);
      series.points = [...combined.values()].sort((a,b)=>a.time-b.time);
      series.seeded = true;
    }).catch(()=>{series.retryAt=Date.now()+30000;}).finally(()=>{series.loading=false;});
  }
  const sampled = Date.parse(sensor.observedAt) || timestamp;
  if (series.points.at(-1)?.time !== sampled && sampled >= cutoff)
    series.points.push({time:sampled,avg:sensor.value});
  series.points = series.points.filter(point=>point.time>=cutoff && point.time<=timestamp);
  series.lastUsed = timestamp;
  return series;
}
function render() {
  const data = snapshot;
  const running = data.state === "running";
  const prefix = data.demo ? "演示 · " : "";
  $("live").textContent = prefix + (states[data.state] || "数据已停止更新");
  $("live").classList.toggle("warning",!running);
  $("pause").textContent = data.state === "paused" ? "继续采集" : "暂停采集";
  $("machine").textContent = [data.machine.manufacturer,data.machine.model,data.machine.cpu].filter(Boolean).join(" · ");
  const banner = $("banner");
  const notices = [];
  if (data.demo) notices.push("演示模式 · 读数来自模拟源，使用独立的历史记录");
  if (!running) notices.push(data.state === "starting" ? "正在等待第一轮采集" : (states[data.state] || "连接已断开"));
  if (data.historyIssue) notices.push(data.historyIssue);
  banner.hidden = !notices.length;
  banner.textContent = notices.join(" · ");
  $("updated").textContent = "最近采样 " + date(data.time) + " · " + data.active.length + " 项告警";
  const risk = data.risk;
  const missing = data.active.filter(a => a.kind === "missing").length;
  $("risk-name").textContent = risk ? names[risk.category] + " · " + risk.name :
    !running ? "等待温度采样" : missing ? "温度传感器读数中断" : "正在观察各模块温度";
  $("risk-detail").textContent = risk ? risk.device + " · " + risk.label + (missing ? " · " + missing + " 项失联" : "") :
    running ? "查看组件读数，或设置适合设备的传感器阈值。" : "";
  $("risk-value").textContent = number(risk?.value);
  $("risk-unit").textContent = risk ? "°C" : "";
  document.querySelector(".hero").dataset.level = risk?.severity || 0;
  const timestamp = Date.parse(data.time);
  for (const [id,series] of graphs)
    if (series.lastUsed < timestamp - overviewSpan) graphs.delete(id);
  const parent = $("cards");
  const expanded = new Set([...parent.querySelectorAll("details[open]")].map(x=>x.dataset.id));
  parent.replaceChildren();
  const groups = Object.entries(names).flatMap(([id, name]) => {
    const sensors = data.sensors.filter(s => s.category === id);
    if (id !== "storage") return [{id, key:id, name, sensors}];
    const disks = new Map();
    for (const sensor of sensors) {
      const key = sensor.hardwareId || sensor.device;
      if (!disks.has(key)) disks.set(key,{id,key,name:sensor.hardwareId ? "硬盘 · " + sensor.device : name,sensors:[]});
      disks.get(key).sensors.push(sensor);
    }
    return [...disks.values()];
  });
  for (const {id,key,name,sensors} of groups) {
    if (!sensors.length) continue;
    const primaryType = id === "fan" ? "fan" : id === "system" ? "time" : "temperature";
    const ranked = sensors.filter(s=>s.value != null && s.type === primaryType)
      .sort((a,b)=>b.value-a.value);
    const leading = ranked[0];
    const card = element("article",undefined,"card");
    const groupAlert = data.active.find(a=>sensors.some(sensor=>sensor.id===a.sensorId));
    const title = element("h3",name + (groupAlert ? " · " + alertKind(groupAlert) : ""),groupAlert?.severity === 2 ? "critical" : groupAlert ? "warning" : "");
    const val = element("div",number(leading?.value),"card-value");
    if (leading) val.append(element("small"," " + leading.unit));
    const stats = element("div",leading ? leading.name : primaryType === "temperature" ? "温度暂不可用" : "主读数不可用","muted");
    const spark = element("canvas",undefined,"spark");
    spark.height = 38;
    spark.setAttribute("aria-hidden","true");
    const detail = element("details");
    detail.dataset.id = key;
    detail.open = expanded.has(key);
    detail.append(element("summary","传感器 · " + sensors.length + " 项"));
    for (const s of sensors) {
      const row = element("div",undefined,"sensor");
      const value = s.type === "thermalThrottle" && s.value != null ? ["未触发","软件热降频","硬件热降频"][s.value] :
        s.type === "diskHealth" && s.value != null ? ["健康","警告","不健康"][s.value] :
        s.id === "windows/ac" && s.value != null ? (s.value ? "已接通" : "未接通") :
        s.type === "status" && s.category === "battery" && s.value != null ? (s.value ? "是" : "否") :
        s.value == null ? "—" : number(s.value) + " " + s.unit;
      row.append(element("strong",label(s) + " · " + value),
        element("span",s.source + " · " + quality[s.status] + (s.reason ? " · " + s.reason : "")),
        element("span","最近成功 " + date(s.lastSuccess)));
      detail.append(row);
    }
    card.append(title,val,stats,spark,detail);
    parent.append(card);
    if (running && leading && Number.isFinite(timestamp) && tab === "overview") {
      const series = overviewSeries(leading,timestamp);
      const valid = series.points.filter(point=>point.avg!=null);
      if (valid.length) {
        const low = Math.min(...valid.map(point=>point.min ?? point.avg));
        const high = Math.max(...valid.map(point=>point.max ?? point.avg));
        stats.textContent = leading.name + (series.seeded ? " · 近 10 分钟最低 " : " · 本页最低 ") + number(low) + " / 最高 " + number(high);
        chart(spark,series.points,true,{from:timestamp-overviewSpan,to:timestamp});
      }
    }
  }
  $("coverage").textContent = data.sensors.filter(s=>s.value != null).length + " 项传感器有读数 · " +
    (data.machine.elevated ? "管理员权限" : "标准权限");
  $("issues").replaceChildren(...data.issues.map(message=>element("li",message)));
  updateSelectors();
}
async function poll() {
  const revision = ++pollRequest;
  clearTimeout(pollId);
  try {
    const next = await api("/api/snapshot");
    if (revision !== pollRequest) return;
    snapshot = next;
    render();
  }
  catch {
    if (revision !== pollRequest) return;
    if (snapshot) {
      for (const s of snapshot.sensors) { s.status="stale"; s.value=null; s.reason="监控服务失去连接"; }
      snapshot.state="stale"; snapshot.active=[]; snapshot.risk=null;
      render();
    } else {
      $("live").textContent = "连接中断";
      $("banner").textContent = "数据已停止更新 · 监控服务失去连接";
      $("banner").hidden = false;
    }
  } finally { if (revision === pollRequest) pollId = setTimeout(poll,3000); }
}
function chart(canvas, points, compact, window) {
  const width = canvas.clientWidth, height = canvas.clientHeight;
  if (!width || !height) return;
  const factor = devicePixelRatio || 1;
  canvas.width = width * factor; canvas.height = height * factor;
  const ctx = canvas.getContext("2d");
  ctx.scale(factor,factor);
  const valid = points.filter(p=>p.avg != null);
  if (!valid.length) return;
  const min = Math.min(...valid.map(p=>p.min ?? p.avg));
  const max = Math.max(...valid.map(p=>p.max ?? p.avg));
  const padding = max === min ? .5 : (max - min) * .05;
  const lo = min - padding, hi = max + padding;
  const p = compact ? 3 : 47, top = compact ? 3 : 16, bottom = height - (compact ? 3 : 31);
  const from = window?.from ?? points[0].time;
  const endTime = window?.to ?? points.at(-1).time;
  const duration = endTime - from || 1;
  const x = time => p + (time - from) / duration * (width - p - 12);
  const y = value => bottom - (value - lo) / (hi - lo) * (bottom - top);
  if (!compact) {
    ctx.font = '11px "Segoe UI"';
    ctx.fillStyle = "#a2b5ca";
    for (let i=0;i<=4;i++) {
      const value = lo + (hi-lo)*i/4;
      const line = bottom - i*(bottom-top)/4;
      ctx.fillText(number(value),2,line+4);
      ctx.strokeStyle="#26374b"; ctx.beginPath(); ctx.moveTo(p,line); ctx.lineTo(width-12,line); ctx.stroke();
    }
    ctx.fillText(date(from),p,height-7);
    const end = date(endTime);
    if (width > 300) ctx.fillText(end,width-12-ctx.measureText(end).width,height-7);
    if (window?.event >= from && window.event <= endTime) {
      const marker = x(window.event);
      ctx.strokeStyle = "#ffbf74";
      ctx.setLineDash([5,4]); ctx.beginPath(); ctx.moveTo(marker,top); ctx.lineTo(marker,bottom); ctx.stroke();
      ctx.setLineDash([]);
    }
  }
  const gaps = points.slice(1).map((p,i)=>p.time-points[i].time).filter(x=>x>0).sort((a,b)=>a-b);
  const cadence = gaps[Math.floor(gaps.length/2)] || 3000;
  ctx.strokeStyle="#6fede0"; ctx.fillStyle="#6fede0"; ctx.lineWidth=2; ctx.beginPath();
  let previous;
  for (const point of points) {
    if (point.avg == null) { previous=null; continue; }
    const px=x(point.time), py=y(point.avg);
    if (!previous || point.time-previous.time > Math.max(12000,cadence*3)) {
      ctx.moveTo(px,py); ctx.lineTo(px+.2,py);
    } else ctx.lineTo(px,py);
    previous=point;
  }
  ctx.stroke();
  return {from,duration,p,width};
}
function datetime(value) {
  const local = new Date(value - new Date(value).getTimezoneOffset()*60000);
  return local.toISOString().slice(0,16);
}
function range() {
  const end = Date.now();
  if ($("range").value === "custom") return [Date.parse($("from").value),Date.parse($("to").value)+59999];
  return [end - Number($("range").value)*60000,end];
}
async function loadHistory() {
  const revision = ++historyRequest;
  const id = $("history-sensor").value;
  const [from,to] = range();
  const bounds = incident && {from,to,event:incident.started*1000};
  if ($("daily").open) loadDaily();
  $("export").removeAttribute("href");
  $("point").textContent="";
  plotted=null;
  chart($("chart"),[],false);
  if (!id || !Number.isFinite(from) || !Number.isFinite(to) || from > to) {
    $("stats").textContent="请选择传感器和有效时间段"; return;
  }
  $("stats").textContent="正在查询";
  const query=new URLSearchParams({sensorId:id,from,to});
  try {
    const {points,summary}=await api("/api/history?"+query);
    if (revision !== historyRequest) return;
    const s=historyCatalog().find(s=>s.id===id);
    const unit=s?.unit || "";
    $("stats").textContent=summary.count ? "最低 "+number(summary.min)+" · 最高 "+number(summary.max)+
      " · 平均 "+number(summary.avg)+" "+unit+" · "+summary.count+" 个有效样本" : "此区间没有有效读数";
    plotted={points,unit,bounds};
    plotted.geometry=chart($("chart"),points,false,bounds);
    $("export").href="/api/export?"+query;
  } catch(err) { if (revision === historyRequest) $("stats").textContent=err.message; }
  if (revision === historyRequest && incident) loadIncident(id,bounds,revision);
}
function clearIncident() {
  incident = null;
  incidentPlots = [];
  $("incident").hidden = true;
  $("incident-charts").replaceChildren();
}
async function loadIncident(primary, bounds, revision) {
  const event = incident;
  const parent = $("incident-charts");
  const status = $("incident-status");
  parent.replaceChildren();
  incidentPlots = [];
  $("incident").hidden = false;
  $("incident-title").textContent = "同期读数 · " + date(bounds.event);
  status.textContent = "正在读取同期读数…";
  const catalog = historyCatalog();
  const trigger = catalog.find(sensor => sensor.id === event.sensorId);
  const associated = event.relatedSensors ?? catalog.filter(sensor => sensor.hardwareId && trigger?.hardwareId &&
    sensor.hardwareId === trigger.hardwareId && ["load","power"].includes(sensor.type)).map(sensor=>sensor.id);
  const related = [...new Set(associated)].filter(id=>id !== primary).map(id=>catalog.find(s=>s.id===id)).filter(Boolean);
  const selected = ["load","power","fan"].map(type=>related.find(s=>s.type===type)).filter(Boolean);
  if (primary !== event.sensorId && trigger) selected.unshift(trigger);
  const readings = await Promise.allSettled(selected.map(sensor =>
    api("/api/history?"+new URLSearchParams({sensorId:sensor.id,from:bounds.from,to:bounds.to}))));
  if (revision !== historyRequest || incident !== event) return;
  if (!selected.length) {
    status.textContent = "这条告警没有可对照的负载、功耗或风扇历史。";
    return;
  }
  status.textContent = "竖线标记告警触发时间，各图使用相同的时间范围。";
  selected.forEach((sensor,i)=>{
    const item = element("article",undefined,"incident-series");
    item.append(element("h3",label(sensor)+(sensor.unit ? " · "+sensor.unit : "")));
    const result = readings[i];
    if (result.status !== "fulfilled" || !result.value.summary.count) {
      item.append(element("p",result.status === "fulfilled" ? "此时段没有有效读数" : result.reason.message,"muted"));
      parent.append(item);
      return;
    }
    const canvas = element("canvas",undefined,"incident-chart");
    canvas.setAttribute("aria-label",label(sensor)+"同期曲线");
    const value = element("p","范围 "+number(result.value.summary.min)+" 至 "+number(result.value.summary.max)+" "+sensor.unit,"muted");
    item.append(canvas,value);
    parent.append(item);
    const plot = {canvas,points:result.value.points,bounds};
    incidentPlots.push(plot);
    chart(canvas,plot.points,false,bounds);
  });
}
async function loadDaily() {
  const revision = ++dailyRequest;
  const table = $("daily-table");
  const status = $("daily-status");
  table.hidden = true;
  const id = $("history-sensor").value;
  const [from,to] = range();
  if (!id || !Number.isFinite(from) || !Number.isFinite(to) || from > to) {
    status.textContent = "请选择传感器和有效时段";
    return;
  }
  status.textContent = "正在统计…";
  try {
    const days = await api("/api/history/daily?"+new URLSearchParams({sensorId:id,from,to}));
    if (revision !== dailyRequest) return;
    const unit = historyCatalog().find(s=>s.id===id)?.unit;
    const rows = days.map(({date,summary}) => {
      const row = element("tr");
      for (const value of [date,number(summary.min),number(summary.max),number(summary.avg),number(summary.count)])
        row.append(element("td",value));
      return row;
    });
    table.tBodies[0].replaceChildren(...rows);
    table.hidden = !rows.length;
    status.textContent = unit ? "单位 "+unit : "";
  } catch (error) {
    if (revision === dailyRequest) status.textContent = error.message;
  }
}
$("chart").addEventListener("pointermove",event=>{
  if (!plotted?.geometry) return;
  const {from,duration,p,width}=plotted.geometry;
  const time = from + (event.offsetX-p)/(width-p-12)*duration;
  const nearest=plotted.points.reduce((best,point)=>!best || Math.abs(point.time-time)<Math.abs(best.time-time)?point:best,null);
  if (nearest) $("point").textContent=date(nearest.time)+" · "+number(nearest.avg)+" "+plotted.unit+
    " · 最低 "+number(nearest.min)+" / 最高 "+number(nearest.max);
});
new ResizeObserver(()=>{
  if(plotted) plotted.geometry=chart($("chart"),plotted.points,false,plotted.bounds);
  for(const plot of incidentPlots) chart(plot.canvas,plot.points,false,plot.bounds);
}).observe($("chart"));
async function loadAlerts() {
  const parent=$("alert-list");
  parent.textContent="正在读取";
  try {
    const items=await api("/api/alerts");
    parent.replaceChildren();
    if (!items.length) parent.textContent="暂无告警事件";
    for (const a of items) {
      const row=element("article",undefined,"entry");
      row.append(element("strong",(names[a.category] || a.category)+" · "+a.name+" · "+(alertKind(a)||a.kind),
        a.severity===2?"critical":"warning"));
      row.append(element("p",date(a.started*1000)+" · "+(a.ended ? (a.endReason || "结束")+" "+date(a.ended*1000) : "进行中"),"muted"));
      row.append(element("p","触发 "+number(a.value)+" · 阈值 "+number(a.threshold)+" · 峰值 "+number(a.peak)+" · 持续 "+a.duration+" 秒","muted"));
      if (a.context) row.append(element("p",a.context,"muted"));
      const jump=element("button","查看异常前后");
      jump.addEventListener("click",async()=>{
        switchTo("history",false);
        incident = a;
        try { recordedSensors = await api("/api/history/sensors"); updateSelectors(); }
        catch { /* Previously discovered sensors remain usable. */ }
        if (incident !== a || tab !== "history") return;
        $("history-category").value="";
        historySensors();
        if (![...$("history-sensor").options].some(o=>o.value===a.sensorId))
          $("history-sensor").add(new Option(a.name,a.sensorId));
        $("history-sensor").value=a.sensorId;
        $("range").value="custom"; $("custom").hidden=false;
        $("from").value=datetime(a.started*1000-300000); $("to").value=datetime((a.ended||a.started)*1000+300000);
        loadHistory();
      });
      row.append(jump); parent.append(row);
    }
  } catch(err) {parent.textContent=err.message;}
}
async function diagnostics() {
  const button=$("reload-diagnostics"); button.disabled=true;
  $("inventory").textContent="正在枚举设备"; $("system-events").textContent="正在查询日志";
  const inventory=api("/api/inventory").then(data=>{
    const parent=$("inventory"); parent.replaceChildren();
    const captions={memory:"内存插槽",disks:"物理磁盘",battery:"系统电池",power:"电源计划",devices:"即插即用设备"};
    for (const [key, group] of Object.entries(data)) {
      const details=element("details",undefined,"diagnostic-group");
      details.append(element("summary",(captions[key] || key)+" · "+(group.error?"不可用":group.data.length+" 项")));
      if (group.error) details.append(element("p",group.error,"muted"));
      for (const item of group.data) details.append(element("p",typeof item==="string"?item:
        Object.entries(item).filter(([,v])=>v!=null).map(([k,v])=>k+" "+(Array.isArray(v)?v.join(", "):v)).join(" · "),"muted"));
      parent.append(details);
    }
  }).catch(err=>{$("inventory").textContent=err.message;});
  const events=api("/api/events").then(items=>{
    const parent=$("system-events"); parent.replaceChildren();
    if (!items.length) parent.textContent="所选事件源没有匹配记录";
    for (const item of items) {
      const row=element("details",undefined,"entry");
      row.append(element("summary",date(item.time)+" · "+item.source+" · "+item.id));
      row.append(element("p",item.message || "事件描述不可用"));
      parent.append(row);
    }
  }).catch(err=>{$("system-events").textContent=err.message;});
  await Promise.allSettled([inventory,events]); button.disabled=false;
}
async function loadSettings() {
  try {
    settings=await api("/api/config");
    draft=structuredClone(settings); draft.rules ||= Object.create(null);
    for (const id of numeric) $(id).value=draft[id];
    for (const id of ["sound","autoStart"]) $(id).checked=draft[id];
    $("autoStart").disabled=Boolean(snapshot?.demo);
    ruleSensors();
  } catch(err) {$("saved").textContent=err.message;}
}
function renderRule() {
  selectedRule=$("rule-sensor").value;
  const current=draft?.rules[selectedRule];
  $("rule-enabled").checked=Boolean(current);
  $("rule-enabled").disabled=!selectedRule;
  for (const id of ruleKeys) $(id).value=current?.[id] ?? defaults[id] ?? "";
  setRuleEnabled();
}
function setRuleEnabled() {
  for (const id of ruleKeys) {
    $(id).disabled=!$("rule-enabled").checked;
    $(id).required=id!=="risePerMinute" && $("rule-enabled").checked;
  }
}
function readRule() {
  if (!selectedRule || !draft) return;
  if (!$("rule-enabled").checked) { delete draft.rules[selectedRule]; return; }
  draft.rules[selectedRule]=Object.fromEntries(ruleKeys.map(id=>[id,$(id).value===""?null:Number($(id).value)]));
}
function switchTo(newTab,load=true) {
  tab=newTab;
  for (const button of document.querySelectorAll("[data-tab]")) {
    const selected=button.dataset.tab===tab;
    $(button.dataset.tab).hidden=!selected;
    button.classList.toggle("selected",selected);
    if(selected) button.setAttribute("aria-current","page"); else button.removeAttribute("aria-current");
  }
  if (newTab==="overview" && snapshot) render();
  if (load && newTab==="history") openHistory();
  if (newTab==="alerts") loadAlerts();
  if (newTab==="settings" && !draft) loadSettings();
}
for(const button of document.querySelectorAll("[data-tab]")) button.onclick=()=>switchTo(button.dataset.tab);
$("pause").onclick=async()=>{
  $("pause").disabled=true;
  try {await api("/api/pause?value="+(snapshot?.state!=="paused"),"POST");await poll();}
  catch(err){$("live").textContent=err.message;} finally{$("pause").disabled=false;}
};
$("history-category").onchange=()=>{historySensors();loadHistory();};
$("history-sensor").onchange=loadHistory;
$("range").onchange=()=>{$("custom").hidden=$("range").value!=="custom";if($("custom").hidden)loadHistory();};
$("query").onclick=loadHistory;
$("clear-incident").onclick=()=>{clearIncident();loadHistory();};
$("daily").ontoggle=()=>{if($("daily").open) loadDaily();};
$("reload-alerts").onclick=loadAlerts;
$("reload-diagnostics").onclick=diagnostics;
$("rule-sensor").onchange=()=>{readRule();renderRule();};
$("rule-enabled").onchange=setRuleEnabled;
$("settings-form").onsubmit=async event=>{
  event.preventDefault();
  if(!draft)return;
  readRule();
  for(const id of numeric)draft[id]=Number($(id).value);
  for(const id of ["sound","autoStart"])draft[id]=$(id).checked;
  for(const [id,rule] of Object.entries(draft.rules)){
    if (rule.warn==null || rule.critical==null || rule.warn>=rule.critical) {
      $("rule-sensor").value=id; renderRule(); $("saved").textContent="请填写温度阈值，严重值须高于预警值"; return;
    }
  }
  try {settings=await api("/api/config","PUT",draft);$("saved").textContent="设置已保存";}
  catch(err){$("saved").textContent=err.message;}
};
$("from").value=datetime(Date.now()-3600000);
$("to").value=datetime(Date.now());
poll();
