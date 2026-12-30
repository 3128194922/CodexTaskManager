import {Button, Checkbox, DrawerBody, DrawerFooter, DrawerHeader, DrawerHeaderTitle, OverlayDrawer, Switch} from '@fluentui/react-components';
import {Dismiss20Regular, FolderOpen20Regular} from '@fluentui/react-icons';
import {useState, type ReactNode} from 'react';
import {invoke} from './bridge';
import {date, modes, type Job, type JobRow, type QuotaConfig, type Snapshot} from './types';

export function Field({label, children, hint}: {label:string; children:ReactNode; hint?:string}) {
  return <label className="field"><span>{label}</span>{children}{hint && <small>{hint}</small>}</label>;
}
function NumberField({label, value, min, max, set}: {label:string; value:number; min:number; max:number; set:(n:number)=>void}) {
  return <Field label={label}><input required type="number" min={min} max={max} value={value} onChange={e=>set(e.target.valueAsNumber)}/></Field>;
}

export function JobEditor({initial, open, snapshot, uncertain, close, save, remove, notify}: {
  initial: Job; open:boolean; snapshot:Snapshot|null; uncertain:boolean; close:()=>void;
  save:(job:Job, confirmDanger:boolean)=>Promise<JobRow>; remove:(id:string)=>Promise<void>; notify:(text:string)=>void;
}) {
  const [job,setJob] = useState(initial);
  const [step,setStep] = useState(0);
  const [confirmed,setConfirmed] = useState(false);
  const [deleteConfirm,setDeleteConfirm] = useState(false);
  const [busy,setBusy] = useState(false);
  const [error,setError] = useState('');
  const names = ['基本信息','提示词','触发条件','权限与会话'];
  const update = <K extends keyof Job>(key:K,value:Job[K]) => setJob(prior=>({...prior,[key]:value}));
  const q = <K extends keyof QuotaConfig>(key:K,value:QuotaConfig[K]) => update('quota',{...job.quota,[key]:value});
  const dangerous = job.sandbox === 'danger-full-access' && job.approvalPolicy === 'never';
  const doSave = async () => {
    setError('');
    if (!job.name.trim() || !job.cwd.trim() || !job.prompt.trim()) {
      setError('请填写任务名称、工作目录和提示词。'); return;
    }
    if (dangerous && !confirmed) {setError('请确认危险权限。'); return;}
    setBusy(true);
    try {
      const result = await save(job, confirmed);
      if (result.schedulerError) {setJob(result.job);setError(result.schedulerError); return;}
      notify('任务配置已保存'); close();
    } catch(e) {setError((e as Error).message);}
    finally {setBusy(false);}
  };
  const choose = async (method:string, key:'cwd'|'prompt') => {
    try { const result = await invoke<string|null>(method); if(result !== null) update(key,result); }
    catch(e) {setError((e as Error).message);}
  };
  const bucketIds = Object.keys(snapshot?.buckets ?? {});
  const bucket = snapshot?.buckets[job.quota.limitId ?? (bucketIds.length===1 ? bucketIds[0] : '')];
  const resets = [job.quota.window !== 'secondary' && bucket?.primary?.resetsAt, job.quota.window !== 'primary' && bucket?.secondary?.resetsAt]
    .filter((value):value is number => typeof value === 'number');
  return <OverlayDrawer open={open} position="end" size="medium" onOpenChange={(_,data)=>{if(!data.open&&!busy) close();}}>
    <DrawerHeader><DrawerHeaderTitle action={<Button appearance="subtle" icon={<Dismiss20Regular/>} aria-label="关闭编辑" onClick={close}/>}>
      {job.id ? '编辑任务' : '新建任务'}
    </DrawerHeaderTitle></DrawerHeader>
    <DrawerBody className="drawer-body">
      <div className="steps" aria-label="配置步骤">{names.map((name,index)=><button type="button" key={name}
        className={index===step?'selected':''} aria-current={index===step?'step':undefined} onClick={()=>{setStep(index);setError('');}}>{name}</button>)}</div>
      {step===0 && <div className="form-grid">
        <Field label="任务名称"><input value={job.name} maxLength={100} onChange={e=>update('name',e.target.value)}/></Field>
        <Field label="工作目录"><div className="input-action"><input value={job.cwd} placeholder="E:\Projects\MyWorkspace" onChange={e=>update('cwd',e.target.value)}/>
          <Button icon={<FolderOpen20Regular/>} onClick={()=>void choose('dialog.pickFolder','cwd')}>浏览</Button></div></Field>
        <div className="two-fields">
          <Field label="模型"><input value={job.model??''} maxLength={128} placeholder="使用 Codex 当前配置" onChange={e=>update('model',e.target.value||null)}/></Field>
          <Field label="推理强度"><select value={job.effort??''} onChange={e=>update('effort',e.target.value||null)}>
            <option value="">使用模型默认值</option>{['none','minimal','low','medium','high','xhigh'].map(value=><option key={value}>{value}</option>)}
          </select></Field>
        </div>
        <Switch label="启用自动触发" checked={job.enabled} onChange={(_,data)=>update('enabled',data.checked)}/>
      </div>}
      {step===1 && <div className="form-grid">
        <div className="row spread"><span>任务提示词</span><Button onClick={()=>void choose('dialog.importPrompt','prompt')}>导入文本</Button></div>
        <textarea className="prompt" aria-label="任务提示词" value={job.prompt} maxLength={100000} onChange={e=>update('prompt',e.target.value)} placeholder="描述希望 Codex 定期执行的工作。"/>
        <small className="muted">{job.prompt.length.toLocaleString()} / 100,000 字符</small>
      </div>}
      {step===2 && <div className="form-grid">
        <Field label="触发方式"><select value={job.triggerMode} onChange={e=>update('triggerMode',e.target.value as Job['triggerMode'])}>
          {Object.entries(modes).map(([key,value])=><option key={key} value={key}>{value}</option>)}</select></Field>
        {job.triggerMode!=='quota' && <>
          <div className="two-fields">
            <Field label="周期"><select value={job.schedule.kind} onChange={e=>update('schedule',{...job.schedule,kind:e.target.value as Job['schedule']['kind']})}>
              <option value="once">仅一次</option><option value="daily">每天</option><option value="weekly">每周</option></select></Field>
            <Field label="本地开始时间"><input type="datetime-local" value={job.schedule.localStart} onChange={e=>update('schedule',{...job.schedule,localStart:e.target.value})}/></Field>
          </div>
          {job.schedule.kind==='weekly' && <fieldset className="weekdays"><legend>执行日</legend>
            {['日','一','二','三','四','五','六'].map((day,index)=><Checkbox key={day} label={'周'+day} checked={job.schedule.days?.includes(index)??false}
              onChange={(_,data)=>update('schedule',{...job.schedule,days:data.checked?[...(job.schedule.days??[]),index]:(job.schedule.days??[]).filter(x=>x!==index)})}/>)}
          </fieldset>}
          <NumberField label="错过补跑宽限（秒）" min={60} max={604800} value={job.schedule.catchUpSec} set={n=>update('schedule',{...job.schedule,catchUpSec:n})}/>
        </>}
        {job.triggerMode!=='schedule' && <>
          <div className="two-fields">
            <Field label="额度桶" hint={bucketIds.length>1?'检测到多个额度桶，请指定一个。':undefined}>
              <input list="quota-buckets" value={job.quota.limitId??''} onChange={e=>q('limitId',e.target.value||null)} placeholder="单桶时自动选择"/>
              <datalist id="quota-buckets">{bucketIds.map(id=><option key={id} value={id}/>)}</datalist></Field>
            <Field label="窗口"><select value={job.quota.window} onChange={e=>q('window',e.target.value as QuotaConfig['window'])}>
              <option value="both">主窗口和次窗口</option><option value="primary">主窗口</option><option value="secondary">次窗口</option></select></Field>
          </div>
          <div className="notice compact">当前主窗口剩余 {bucket?.primary ? 100-bucket.primary.usedPercent+'%' : '—'} · 次窗口剩余 {bucket?.secondary ? 100-bucket.secondary.usedPercent+'%' : '—'}
            {resets.length>0 && <div>下一次窗口重置 {date(Math.min(...resets))}</div>}</div>
          <div className="two-fields">
            <Field label="条件"><select value={job.quota.kind} onChange={e=>q('kind',e.target.value as QuotaConfig['kind'])}>
              <option value="remaining_at_least">剩余额度达到阈值</option><option value="on_reset">{job.triggerMode==='quota'?'窗口重置后':'窗口额度可用'}</option></select></Field>
            {job.quota.kind==='remaining_at_least'
              ? <NumberField label="最少剩余（%）" min={1} max={100} value={job.quota.remainingPercent} set={n=>q('remainingPercent',n)}/>
              : job.triggerMode==='quota' && <NumberField label="重置后延迟（秒）" min={0} max={86400} value={job.quota.delayAfterResetSec} set={n=>q('delayAfterResetSec',n)}/>}
          </div>
          <div className="two-fields">
            <NumberField label="最长等待（秒）" min={60} max={604800} value={job.quota.maxWaitSec} set={n=>q('maxWaitSec',n)}/>
            {job.triggerMode==='quota' && <NumberField label="额度补跑宽限（秒）" min={60} max={604800} value={job.quota.catchUpWindowSec} set={n=>q('catchUpWindowSec',n)}/>}
          </div>
          {job.triggerMode==='schedule_with_quota_gate' && <div className="two-fields">
            <Field label="额度不足"><select value={job.quota.onInsufficient} onChange={e=>q('onInsufficient',e.target.value as 'wait'|'skip')}><option value="wait">等待</option><option value="skip">跳过</option></select></Field>
            <Field label="额度未知"><select value={job.quota.onQuotaUnknown} onChange={e=>q('onQuotaUnknown',e.target.value as 'wait'|'skip')}><option value="wait">等待</option><option value="skip">跳过</option></select></Field>
          </div>}
          <Switch label="要求普通用量许可" checked={job.quota.requireOrdinaryUsage} disabled={job.quota.kind==='remaining_at_least'} onChange={(_,data)=>q('requireOrdinaryUsage',data.checked)}/>
          {job.triggerMode==='quota' && job.quota.kind==='remaining_at_least' && <>
            <Switch label="每个窗口组合只触发一次" checked={job.quota.fireOncePerWindow} onChange={(_,data)=>q('fireOncePerWindow',data.checked)}/>
            {!job.quota.fireOncePerWindow && <NumberField label="冷却间隔（秒）" min={60} max={604800} value={job.quota.cooldownSec} set={n=>q('cooldownSec',n)}/>}
          </>}
        </>}
      </div>}
      {step===3 && <div className="form-grid">
        <div className="two-fields">
          <Field label="沙箱"><select value={job.sandbox} onChange={e=>{update('sandbox',e.target.value);setConfirmed(false);}}>
            {['workspace-write','read-only','danger-full-access'].map(value=><option key={value}>{value}</option>)}</select></Field>
          <Field label="审批策略"><select value={job.approvalPolicy} onChange={e=>{update('approvalPolicy',e.target.value);setConfirmed(false);}}>
            {['on-request','never','on-failure','untrusted'].map(value=><option key={value}>{value}</option>)}</select></Field>
        </div>
        {dangerous && <div className="notice danger"><strong>完全访问且无需审批</strong><p>自动运行的任务可访问和修改当前账号可访问的文件。</p>
          <Checkbox label="我确认启用此权限组合" checked={confirmed} onChange={(_,data)=>setConfirmed(data.checked===true)}/></div>}
        <div className="two-fields">
          <Field label="会话策略"><select value={job.threadPolicy} onChange={e=>update('threadPolicy',e.target.value)}>
            <option value="new">每次创建新会话</option><option value="reuse">复用本任务会话</option></select></Field>
          <NumberField label="总运行超时（秒）" min={15} max={86400} value={job.timeoutSec} set={n=>update('timeoutSec',n)}/>
        </div>
        <Field label="额度耗尽时"><select value={job.quotaPolicy} onChange={e=>update('quotaPolicy',e.target.value)}>
          <option value="stop">结束本次运行</option><option value="wait_and_resume">等待确认额度后续跑</option></select></Field>
        <Field label="桌面会话"><select value={job.visibility} onChange={e=>update('visibility',e.target.value)}>
          <option value="desktop">在 Codex 桌面端保留会话</option><option value="open_on_manual_completion">手动运行完成后打开会话</option>
        </select></Field>
        {job.quotaPolicy==='wait_and_resume' && <NumberField label="最多续跑次数" min={0} max={10} value={job.maxResumes} set={n=>update('maxResumes',n)}/>}
        <div className="notice"><strong>Windows 任务计划程序变更</strong><p>
          {!job.enabled ? '移除本任务的自动触发。' : job.triggerMode==='quota' ? '使用共享额度看门狗。' :
            (job.id?'更新此任务的独立计划。':'注册一个独立计划任务。') + (job.triggerMode==='schedule_with_quota_gate'?' 同时启用共享额度看门狗。':'')}
        </p></div>
        {uncertain && <div className="notice danger">此任务有待核对的运行，后续触发会被阻止。</div>}
      </div>}
      {error && <p className="notice danger" role="alert">{error}</p>}
      {deleteConfirm && <div className="notice danger"><p>删除任务配置及其自动触发，保留历史运行记录。</p>
        <Button disabled={busy} onClick={async()=>{setBusy(true);try{await remove(job.id);notify('任务已删除');close();}catch(e){setError((e as Error).message);}finally{setBusy(false);}}}>确认删除</Button>
      </div>}
    </DrawerBody>
    <DrawerFooter className="drawer-footer">
      {job.id && <Button appearance="subtle" onClick={()=>setDeleteConfirm(!deleteConfirm)} disabled={busy}>删除任务</Button>}
      <div className="grow"/>
      {step>0 && <Button disabled={busy} onClick={()=>setStep(step-1)}>上一步</Button>}
      {step<3 ? <Button appearance="primary" disabled={busy} onClick={()=>setStep(step+1)}>下一步</Button>
        : <Button appearance="primary" disabled={busy || (dangerous&&!confirmed)} onClick={()=>void doSave()}>{busy?'正在保存…':'保存任务'}</Button>}
    </DrawerFooter>
  </OverlayDrawer>;
}
