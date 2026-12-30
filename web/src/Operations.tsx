import {Button, Switch} from '@fluentui/react-components';
import {ArrowClockwise20Regular, Copy20Regular} from '@fluentui/react-icons';
import {useEffect,useState} from 'react';
import {copyText,invoke} from './bridge';
import {Field} from './JobEditor';
import {Badge} from './RunPage';
import {date,status,type DoctorReport,type QuotaWindow,type SchedulerReport,type Settings,type Snapshot,type State} from './types';

export function QuotaPage({state,notice}:{state:State;notice:(text:string)=>void}) {
  const [snap,setSnap]=useState<Snapshot|null>(state.quota);
  const [history,setHistory]=useState<Snapshot[]>([]);
  const [bucket,setBucket]=useState('');
  const [busy,setBusy]=useState(false);
  const [now,setNow]=useState(Date.now()/1000);
  const refresh=async (read:boolean)=>{
    setBusy(true);
    try{const data=await invoke<{snapshot:Snapshot|null;history:Snapshot[]}>(read?'quota.read':'quota.latest');setSnap(data.snapshot);setHistory(data.history);}
    catch(e){notice((e as Error).message);}finally{setBusy(false);}
  };
  useEffect(()=>{void refresh(false);const t=window.setInterval(()=>setNow(Date.now()/1000),1000);return()=>window.clearInterval(t);},[]);
  useEffect(()=>{if(state.quota&&(!snap||state.quota.fetchedAt>snap.fetchedAt))setSnap(state.quota);},[state.quota,snap]);
  const keys=Object.keys(snap?.buckets??{});
  const selected=keys.includes(bucket)?bucket:keys[0];
  const detail=snap?.buckets[selected];
  return <>
    <div className="panel quota-toolbar row spread">
      <div className="row">{snap&&<Badge value={snap.status}/>}<span>读取时间 {date(snap?.fetchedAt)}</span>
        {keys.length>0&&<select aria-label="额度桶" value={selected} onChange={e=>setBucket(e.target.value)}>{keys.map(id=><option key={id}>{id}</option>)}</select>}
      </div>
      <Button icon={<ArrowClockwise20Regular/>} disabled={busy} onClick={()=>void refresh(true)}>{busy?'正在读取…':'读取额度'}</Button>
    </div>
    <div className="two-panels">
      <QuotaCard name="主窗口" window={detail?.primary} now={now}/>
      <QuotaCard name="次窗口" window={detail?.secondary} now={now}/>
    </div>
    <section className="panel operations-section"><h2>用量许可</h2><dl className="metrics-list">
      <div><dt>普通用量</dt><dd>{snap?.ordinaryUsageAllowed===true?'可用':snap?.ordinaryUsageAllowed===false?'受限':'未知'}</dd></div>
      <div><dt>Credits</dt><dd>{detail?.creditsBalance??(detail?.hasCredits===true?'有余额':detail?.hasCredits===false?'无余额':'—')}</dd></div>
      <div><dt>个人额度剩余</dt><dd>{detail?.individualRemaining!=null?detail.individualRemaining+'%':'—'}</dd></div>
      {detail?.rateLimitReachedType&&<div><dt>限制状态</dt><dd>{detail.rateLimitReachedType}</dd></div>}
    </dl></section>
    <section className="panel operations-section"><h2>等待中的触发</h2>
      {!state.triggers.length&&!state.gates.length&&<p className="muted">当前没有额度触发等待。</p>}
      {state.triggers.map(trigger=><div className="data-row" key={trigger.jobId}><strong>{state.jobs.find(row=>row.job.id===trigger.jobId)?.job.name??trigger.jobId}</strong>
        <Badge value={trigger.status}/><span className="muted">{trigger.reason??''} · 下次检查 {date(trigger.nextCheckAt)}</span></div>)}
      {state.gates.map(gate=><div className="data-row" key={gate.jobId+gate.slotEpoch}><strong>{state.jobs.find(row=>row.job.id===gate.jobId)?.job.name??gate.jobId}</strong>
        <Badge value="waiting_quota"/><span className="muted">计划 {date(gate.slotEpoch)} · 最晚 {date(gate.deadline)}</span></div>)}
    </section>
    {history.length>0&&selected&&<section className="panel operations-section"><h2>近期额度快照</h2>
      <div className="history-chart" aria-label="主窗口历史用量">{history.slice(0,24).reverse().map(item=>{
        const used=item.buckets[selected]?.primary?.usedPercent;
        return <div key={item.fetchedAt} title={date(item.fetchedAt)+' · '+(used==null?'未知':used+'% 已用')}>
          <span style={{height:(used==null?0:Math.max(2,used))+'%'}}/></div>;
      })}</div>
      <p className="muted">主窗口已使用比例 · {selected}</p>
    </section>}
  </>;
}
function QuotaCard({name,window,now}:{name:string;window?:QuotaWindow|null;now:number}) {
  const left=Math.max(0,(window?.resetsAt??0)-now);
  const remaining=window?100-window.usedPercent:0;
  return <section className="panel quota-card"><div className="quota-ring" style={{'--value':remaining+'%'} as React.CSSProperties}><strong>{window?remaining+'%':'—'}</strong></div>
    <div><h2>{name}</h2><p>{window?window.windowDurationMins+' 分钟额度周期':'暂无可用快照'}</p>
      <span className="muted">重置 {date(window?.resetsAt)}{window&&left>0?' · '+Math.floor(left/3600)+' 时 '+Math.floor(left%3600/60)+' 分':''}</span></div></section>;
}

export function DoctorPage({notice,onReport}:{notice:(text:string)=>void;onReport:(report:DoctorReport)=>void}) {
  const [report,setReport]=useState<DoctorReport|null>(null);
  const [scheduler,setScheduler]=useState<SchedulerReport|null>(null);
  const [busy,setBusy]=useState(false);
  const run=async(reconcile:boolean)=>{
    setBusy(true);
    try{
      if(reconcile) setScheduler(await invoke<SchedulerReport>('scheduler.reconcile'));
      else {const value=await invoke<DoctorReport>('doctor.run');setReport(value);setScheduler(value.scheduler);onReport(value);}
    }catch(e){notice((e as Error).message);}finally{setBusy(false);}
  };
  const titles:Record<string,string>={scheduler:'任务计划程序',engine:'Codex CLI',desktop:'Codex 桌面端',login:'登录状态',contract:'协议契约',
    handshake:'App Server 握手',quota:'额度接口',stamp:'任务会话标记','desktop-ipc':'桌面 IPC',protocol:'协议连接'};
  return <>
    <div className="row operations-actions">
      <Button appearance="primary" icon={<ArrowClockwise20Regular/>} disabled={busy} onClick={()=>void run(false)}>{busy?'正在检查…':'运行诊断'}</Button>
      <Button disabled={busy} onClick={()=>void run(true)}>对账并修复</Button>
      <Button icon={<Copy20Regular/>} disabled={!report} onClick={()=>void copyText(JSON.stringify({time:report?.time,checks:report?.checks.map(({name,status})=>({name,status})),
        scheduler:{available:scheduler?.available,statuses:scheduler?.items.map(item=>item.status),legacyCount:scheduler?.legacy.length}},null,2)).then(()=>notice('脱敏报告已复制'),e=>notice(e.message))}>复制脱敏报告</Button>
    </div>
    <section className="panel operations-section"><h2>连接检查</h2>
      {!report&&<p className="muted">运行诊断以检查本机引擎、额度和计划任务。</p>}
      {report?.checks.map(check=><div className="data-row" key={check.name}><strong>{titles[check.name]??check.name}</strong>
        <Badge value={check.status}/><span className="muted">{check.detail}</span></div>)}
    </section>
    {scheduler&&<section className="panel operations-section"><h2>Windows 任务树</h2>
      <p className="mono muted">{scheduler.folder}</p>
      {scheduler.items.map(item=><div className="data-row" key={item.name}><code>{item.name}</code><Badge value={item.status}/><span>{item.detail}</span></div>)}
      {scheduler.legacy.length>0&&<div className="notice"><strong>发现外部旧任务</strong><ul>{scheduler.legacy.map(name=><li key={name}>{name}</li>)}</ul></div>}
    </section>}
  </>;
}

export function SettingsPage({settings,save}:{settings:Settings;save:(value:Settings)=>Promise<void>}) {
  const [draft,setDraft]=useState(settings);
  const [busy,setBusy]=useState(false);
  const update=<K extends keyof Settings>(key:K,value:Settings[K])=>setDraft(old=>({...old,[key]:value}));
  return <section className="panel operations-section settings">
    <h2>应用偏好</h2><div className="form-grid">
      <Field label="外观"><select value={draft.theme} onChange={e=>update('theme',e.target.value as Settings['theme'])}>
        <option value="system">跟随系统</option><option value="light">浅色</option><option value="dark">深色</option></select></Field>
      <Field label="界面语言"><select value={draft.language} onChange={()=>{}}><option value="zh-CN">简体中文</option></select></Field>
      <Field label="Codex CLI 路径" hint="优先查找 Codex 桌面端随附的本机 CLI。"><input placeholder="自动查找 codex.exe" value={draft.enginePath??''} onChange={e=>update('enginePath',e.target.value||null)}/></Field>
      <div className="two-fields">
        <Field label="终态记录保留天数"><input type="number" min={1} max={3650} value={draft.retentionDays} onChange={e=>update('retentionDays',e.target.valueAsNumber)}/></Field>
        <Field label="每个任务至少保留记录数"><input type="number" min={1} max={1000} value={draft.keepRuns} onChange={e=>update('keepRuns',e.target.valueAsNumber)}/></Field>
      </div>
      <Switch checked={draft.reconcileOnStartup} label="应用启动时自动对账" onChange={(_,data)=>update('reconcileOnStartup',data.checked)}/>
      <div><Button appearance="primary" disabled={busy} onClick={async()=>{setBusy(true);try{await save(draft);}finally{setBusy(false);}}}>保存设置</Button></div>
    </div>
  </section>;
}
