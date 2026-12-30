import {Button, Checkbox, DrawerBody, DrawerFooter, DrawerHeader, DrawerHeaderTitle, InlineDrawer, Switch} from '@fluentui/react-components';
import {Dismiss20Regular, FolderOpen20Regular} from '@fluentui/react-icons';
import {useEffect, useRef, useState, type ReactNode} from 'react';
import {invoke} from './bridge';
import {Choice, ChoiceField} from './Choice';
import {ThreadPicker} from './ThreadPicker';
import {date, modes, type Job, type JobRow, type ModelInfo, type QuotaConfig, type Snapshot} from './types';

export function Field({label, children, hint}: {label:string; children:ReactNode; hint?:string}) {
  return <label className="field"><span>{label}</span>{children}{hint && <small>{hint}</small>}</label>;
}
function NumberField({label, value, min, max, set}: {label:string; value:number; min:number; max:number; set:(n:number)=>void}) {
  return <Field label={label}><input required type="number" min={min} max={max} value={value} onChange={e=>set(e.target.valueAsNumber)}/></Field>;
}

const effortOptions: [string, string][] = [['', '使用模型默认值'],
  ...['none','minimal','low','medium','high','xhigh'].map((value): [string, string] => [value, value])];
const triggerOptions = Object.keys(modes).map(key => {
  const mode = key as Job['triggerMode'];
  return [mode, modes[mode]] as const;
});
const waitOptions = [['wait', '等待'], ['skip', '跳过']] as const;

export function JobEditor({initial, snapshot, uncertain, close, save, remove, notify}: {
  initial: Job; snapshot:Snapshot|null; uncertain:boolean; close:()=>void;
  save:(job:Job, confirmDanger:boolean)=>Promise<JobRow>; remove:(id:string)=>Promise<void>; notify:(text:string)=>void;
}) {
  const [job,setJob] = useState(initial);
  const [step,setStep] = useState(0);
  const [confirmed,setConfirmed] = useState(false);
  const [deleteConfirm,setDeleteConfirm] = useState(false);
  const [busy,setBusy] = useState(false);
  const [error,setError] = useState('');
  const [models,setModels] = useState<ModelInfo[]|null>(null);
  const [modelsError,setModelsError] = useState('');
  const [loadingModels,setLoadingModels] = useState(true);
  const nameInput = useRef<HTMLInputElement>(null);
  useEffect(() => { nameInput.current?.focus(); }, []);
  const loadModels = async () => {
    setLoadingModels(true); setModelsError('');
    try {
      const result = await invoke<ModelInfo[]>('models.list');
      setModels(Array.isArray(result) ? result : []);
    } catch(e) {setModelsError((e as Error).message);}
    finally {setLoadingModels(false);}
  };
  useEffect(() => { void loadModels(); }, []);
  const names = ['基本信息','提示词','触发条件','权限与会话'];
  const update = <K extends keyof Job>(key:K,value:Job[K]) => setJob(prior=>({...prior,[key]:value}));
  const q = <K extends keyof QuotaConfig>(key:K,value:QuotaConfig[K]) => update('quota',{...job.quota,[key]:value});
  const dangerous = job.sandbox === 'danger-full-access' && job.approvalPolicy === 'never';
  const modelList = models ?? [];
  const selectedModel = modelList.find(model => model.id === job.model);
  const modelKnown = !job.model || !models || !!selectedModel;
  const modelOptions: [string,string][] = [['', '使用 Codex 当前配置'],
    ...modelList.map((model): [string,string] => [model.id, model.name || model.id])];
  if (job.model && !selectedModel) modelOptions.push([job.model, models ? `${job.model}（不可用）` : job.model]);
  const doSave = async () => {
    setError('');
    if (job.threadPolicy === 'existing' && !job.targetThreadId) {setError('请选择一个未归档会话。'); return;}
    if (!job.name.trim() || !job.cwd.trim() || !job.prompt.trim()) {
      setError('请填写任务名称、工作目录和提示词。'); return;
    }
    if (job.model && !models && !modelsError) {setError('正在读取可用模型，请稍候。'); return;}
    if (models && job.model && !models.some(model => model.id === job.model)) {
      setStep(0); setError('所选模型不在当前可用列表，请重新选择。'); return;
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
  return <InlineDrawer open position="end" surfaceMotion={null} className="job-editor" role="region" aria-labelledby="job-editor-title"
    onKeyDown={event=>{
      if (event.key==='Escape' && !event.defaultPrevented && !busy
        && !(event.target instanceof Element && event.target.closest('[role=combobox][aria-expanded=true]'))) close();
    }}>
    <DrawerHeader><DrawerHeaderTitle heading={{id:'job-editor-title'}}
      action={<Button appearance="subtle" icon={<Dismiss20Regular/>} aria-label="关闭编辑" onClick={close} disabled={busy}/>}>
      {job.id ? '编辑任务' : '新建任务'}
    </DrawerHeaderTitle></DrawerHeader>
    <DrawerBody className="drawer-body">
      <div className="steps" aria-label="配置步骤">{names.map((name,index)=><button type="button" key={name}
        className={index===step?'selected':''} aria-current={index===step?'step':undefined} onClick={()=>{setStep(index);setError('');}}>{name}</button>)}</div>
      {step===0 && <div className="form-grid">
        <Field label="任务名称"><input ref={nameInput} value={job.name} maxLength={100} onChange={e=>update('name',e.target.value)}/></Field>
        <Field label="工作目录"><div className="input-action"><input value={job.cwd} placeholder="E:\Projects\MyWorkspace" onChange={e=>update('cwd',e.target.value)}/>
          <Button icon={<FolderOpen20Regular/>} onClick={()=>void choose('dialog.pickFolder','cwd')}>浏览</Button></div></Field>
        <div className="two-fields">
          <div className="field">
            <span>模型</span>
            <Choice label="模型" value={job.model??''} options={modelOptions} onChange={value=>update('model',value||null)}/>
            {loadingModels ? <small>正在读取可用模型…</small>
              : modelsError ? <small role="alert">无法读取可用模型：{modelsError} <button type="button" className="text-link" onClick={()=>void loadModels()}>重试</button></small>
              : !modelKnown ? <small role="alert">当前模型不在可用列表，请重新选择。</small>
              : selectedModel?.description ? <small>{selectedModel.description}</small> : null}
          </div>
          <ChoiceField label="推理强度" value={job.effort??''} options={effortOptions} onChange={value=>update('effort',value||null)}/>
        </div>
        <Switch label="启用自动触发" checked={job.enabled} onChange={(_,data)=>update('enabled',data.checked)}/>
      </div>}
      {step===1 && <div className="form-grid">
        <div className="row spread"><span>任务提示词</span><Button onClick={()=>void choose('dialog.importPrompt','prompt')}>导入文本</Button></div>
        <textarea className="prompt" aria-label="任务提示词" value={job.prompt} maxLength={100000} onChange={e=>update('prompt',e.target.value)} placeholder="描述希望 Codex 定期执行的工作。"/>
        <small className="muted">{job.prompt.length.toLocaleString()} / 100,000 字符</small>
      </div>}
      {step===2 && <div className="form-grid">
        <ChoiceField label="触发方式" value={job.triggerMode} options={triggerOptions} onChange={value=>update('triggerMode',value)}/>
        {job.triggerMode!=='quota' && <>
          <div className="two-fields">
            <ChoiceField label="周期" value={job.schedule.kind} options={ [['once','仅一次'],['daily','每天'],['weekly','每周']] }
              onChange={value=>update('schedule',{...job.schedule,kind:value})}/>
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
            <ChoiceField label="窗口" value={job.quota.window}
              options={ [['both','主窗口和次窗口'],['primary','主窗口'],['secondary','次窗口']] } onChange={value=>q('window',value)}/>
          </div>
          <div className="notice compact">当前主窗口剩余 {bucket?.primary ? 100-bucket.primary.usedPercent+'%' : '—'} · 次窗口剩余 {bucket?.secondary ? 100-bucket.secondary.usedPercent+'%' : '—'}
            {resets.length>0 && <div>下一次窗口重置 {date(Math.min(...resets))}</div>}</div>
          <div className="two-fields">
            <ChoiceField label="条件" value={job.quota.kind} onChange={value=>q('kind',value)}
              options={ [['remaining_at_least','剩余额度达到阈值'],['on_reset',job.triggerMode==='quota'?'窗口重置后':'窗口额度可用']] }/>
            {job.quota.kind==='remaining_at_least'
              ? <NumberField label="最少剩余（%）" min={1} max={100} value={job.quota.remainingPercent} set={n=>q('remainingPercent',n)}/>
              : job.triggerMode==='quota' && <NumberField label="重置后延迟（秒）" min={0} max={86400} value={job.quota.delayAfterResetSec} set={n=>q('delayAfterResetSec',n)}/>}
          </div>
          <div className="two-fields">
            <NumberField label="最长等待（秒）" min={60} max={604800} value={job.quota.maxWaitSec} set={n=>q('maxWaitSec',n)}/>
            {job.triggerMode==='quota' && <NumberField label="额度补跑宽限（秒）" min={60} max={604800} value={job.quota.catchUpWindowSec} set={n=>q('catchUpWindowSec',n)}/>}
          </div>
          {job.triggerMode==='schedule_with_quota_gate' && <div className="two-fields">
            <ChoiceField label="额度不足" value={job.quota.onInsufficient} options={waitOptions} onChange={value=>q('onInsufficient',value)}/>
            <ChoiceField label="额度未知" value={job.quota.onQuotaUnknown} options={waitOptions} onChange={value=>q('onQuotaUnknown',value)}/>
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
          <ChoiceField label="沙箱" value={job.sandbox}
            options={['workspace-write','read-only','danger-full-access'].map(value=>[value,value] as const)}
            onChange={value=>{update('sandbox',value);setConfirmed(false);}}/>
          <ChoiceField label="审批策略" value={job.approvalPolicy}
            options={['on-request','never','on-failure','untrusted'].map(value=>[value,value] as const)}
            onChange={value=>{update('approvalPolicy',value);setConfirmed(false);}}/>
        </div>
        {dangerous && <div className="notice danger"><strong>完全访问且无需审批</strong><p>自动运行的任务可访问和修改当前账号可访问的文件。</p>
          <Checkbox label="我确认启用此权限组合" checked={confirmed} onChange={(_,data)=>setConfirmed(data.checked===true)}/></div>}
        <ChoiceField label="会话策略" value={job.threadPolicy}
          options={ [['new','每次创建新会话'],['reuse','复用本任务会话'],['existing','选择未归档会话']] }
          onChange={value=>update('threadPolicy',value)}/>
        {job.threadPolicy==='existing' && <ThreadPicker value={job.targetThreadId??null} onSelect={thread => {
          setJob(prior => ({...prior,targetThreadId:thread.id,cwd:prior.cwd || thread.cwd || ''}));
        }}/>}
        <small className="muted">任务运行到完成或额度不足。额度恢复后可由下一次额度触发发送新提示词。</small>
        <ChoiceField label="桌面会话" value={job.visibility} onChange={value=>update('visibility',value)}
          options={ [['desktop','在 Codex 桌面端保留会话'],['open_on_manual_completion','手动运行完成后打开会话']] }/>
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
  </InlineDrawer>;
}
