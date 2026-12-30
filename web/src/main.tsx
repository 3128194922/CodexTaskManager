import {Button, FluentProvider, Switch, webDarkTheme, webLightTheme} from '@fluentui/react-components';
import {Add20Regular, CalendarClock20Regular, ChevronRight20Regular, Clock20Regular,
  DarkTheme20Regular, DocumentBulletList20Regular, Flash20Regular, HeartPulse20Regular, Play20Regular,
  Search20Regular, Settings20Regular, WeatherSunny20Regular} from '@fluentui/react-icons';
import {useEffect,useLayoutEffect,useRef,useState} from 'react';
import {createRoot} from 'react-dom/client';
import {invoke,listen} from './bridge';
import {JobEditor} from './JobEditor';
import {DoctorPage,QuotaPage,SettingsPage} from './Operations';
import {Badge,RunPage} from './RunPage';
import {active,date,empty,modes,newJob,status,type DoctorReport,type Job,type JobRow,type State,type Theme} from './types';
import './style.css';

const pages=[
  {key:'jobs',title:'任务',icon:CalendarClock20Regular},
  {key:'runs',title:'运行记录',icon:DocumentBulletList20Regular},
  {key:'quota',title:'额度',icon:Flash20Regular},
  {key:'doctor',title:'诊断',icon:HeartPulse20Regular},
  {key:'settings',title:'设置',icon:Settings20Regular}
] as const;
type Page=(typeof pages)[number]['key'];

function App() {
  const [state,setState]=useState<State>(empty);
  const [theme,setTheme]=useState<Theme>({dark:matchMedia('(prefers-color-scheme: dark)').matches,highContrast:false});
  const [page,setPage]=useState<Page>('jobs');
  const [editor,setEditor]=useState<Job|null>(null);
  const editorTrigger=useRef<HTMLElement|null>(null);
  const [selection,setSelection]=useState<string|null>(null);
  const [toast,setToast]=useState('');
  const [bootError,setBootError]=useState('');
  const [loading,setLoading]=useState(true);
  const [report,setReport]=useState<DoctorReport|null>(null);
  const [search,setSearch]=useState('');
  const [onlyEnabled,setOnlyEnabled]=useState(false);
  const [rowBusy,setRowBusy]=useState('');
  const dark=state.settings.theme==='system'?theme.dark:state.settings.theme==='dark';
  const shellTheme=dark?{...webDarkTheme,colorBrandBackground:'#80b9ff',colorBrandBackgroundHover:'#9bcaff',
    colorBrandBackgroundPressed:'#b5d8ff',colorNeutralForegroundOnBrand:'#09213a',
    colorNeutralForeground1:'#eaf1fb',colorNeutralBackground1:'#182638',colorNeutralBackground1Hover:'#243b56',
    colorNeutralBackground1Pressed:'#293f5a',colorNeutralBackground1Selected:'#203a57'}:
    {...webLightTheme,colorBrandBackground:'#145ca8',colorBrandBackgroundHover:'#0d4789',colorBrandBackgroundPressed:'#083568'};
  const bootstrap=async()=>{
    setLoading(true);setBootError('');
    try{const result=await invoke<{state:State;theme:Theme}>('app.bootstrap');setState(result.state);setTheme(result.theme);}
    catch(e){setBootError((e as Error).message);}finally{setLoading(false);}
  };
  useEffect(()=>{
    const unsubscribe=listen<State>('app.state',setState);
    const stopTheme=listen<Theme>('theme.changed',setTheme);
    void bootstrap();
    return()=>{unsubscribe();stopTheme();};
  },[]);
  useEffect(()=>{if(!toast)return;const timer=window.setTimeout(()=>setToast(''),4800);return()=>window.clearTimeout(timer);},[toast]);
  useLayoutEffect(()=>{document.documentElement.dataset.theme=dark?'dark':'light';},[dark]);
  const action=async(method:string,params:object,success?:string)=>{
    try{const result=await invoke(method,params);if(result===false) setToast('该操作当前不可用。');else if(success)setToast(success);}
    catch(e){setToast((e as Error).message);}
  };
  const header=pages.find(entry=>entry.key===page)!;
  const enabled=state.jobs.filter(row=>row.job.enabled);
  const pending=state.jobs.filter(row=>row.schedulerState==='error'||row.schedulerState==='pending');
  const shown=state.jobs.filter(row=>(!onlyEnabled||row.job.enabled)
    && (!search||[row.job.name,row.job.cwd].some(value=>value.toLocaleLowerCase().includes(search.toLocaleLowerCase()))));
  const running=state.runs.filter(active);
  const login=report?.checks.find(check=>check.name==='login')?.status;
  const engine=report?.checks.find(check=>check.name==='engine')?.status;
  const changeTheme=async()=>{try{const settings=await invoke<State['settings']>('settings.save',{settings:{...state.settings,theme:dark?'light':'dark'}});
    setState(old=>({...old,settings}));}catch(e){setToast((e as Error).message);}};
  const updateRow=(row:JobRow)=>setState(old=>({...old,jobs:[row,...old.jobs.filter(item=>item.job.id!==row.job.id)]}));
  const edit=(job:Job,trigger:HTMLElement)=>{editorTrigger.current=trigger;setEditor(job);};
  const closeEditor=()=>{
    const trigger=editorTrigger.current;
    editorTrigger.current=null;
    setEditor(null);
    requestAnimationFrame(()=>{if(trigger?.isConnected) trigger.focus({preventScroll:true});});
  };
  return <FluentProvider theme={shellTheme}>
    <div className={'shell '+(dark?'dark':'light')+(theme.highContrast?' contrast':'')+(editor?' editing':'')}>
      <aside className="rail">
        <div className="brand"><div className="brand-mark"><CalendarClock20Regular/></div><div><strong>Codex</strong><span>任务管理器</span></div></div>
        <nav aria-label="主导航">{pages.map(({key,title,icon:Icon})=><button key={key} className={page===key?'current':''}
          aria-label={title} title={title} aria-current={page===key?'page':undefined} onClick={()=>setPage(key)}><Icon/><span>{title}</span>{page===key&&<ChevronRight20Regular className="nav-chevron"/>}</button>)}</nav>
        <div className="rail-footer"><span className="connection-dot"/><div><strong>本机工作区</strong><small>Windows · App Server</small></div></div>
      </aside>
      <div className="workspace">
        <header className="topbar">
          <div className="breadcrumb">工作区 <ChevronRight20Regular/> <span>{header.title}</span></div>
          <div className="row top-statuses">
            <button onClick={()=>setPage('doctor')} className="text-link"><i className={pending.length?'dot warn':'dot'}/>{pending.length?'计划待检查':'计划任务'}</button>
            <button onClick={()=>setPage('doctor')} className="text-link"><i className={engine==='ok'?'dot good':'dot'}/>{login==='ok'?'Codex 已连接':'Codex 连接'}</button>
            <Button appearance="subtle" aria-label={dark?'切换浅色':'切换深色'} icon={dark?<WeatherSunny20Regular/>:<DarkTheme20Regular/>} onClick={()=>void changeTheme()}/>
          </div>
        </header>
        <main className="content">
          <div className="page-title">
            <div><h1>{header.title}</h1><p>{{jobs:'配置和管理本机 Codex 自动运行任务。',runs:'查看执行状态、实时输出和 Codex 会话。',quota:'查看额度窗口与等待触发的任务。',doctor:'检查本机连接、协议和任务计划程序。',settings:'自定义工作区与运行记录保留策略。'}[page]}</p></div>
            {page==='jobs'&&<Button appearance="primary" size="large" icon={<Add20Regular/>} disabled={loading||!!bootError||!!editor} onClick={event=>edit(newJob(),event.currentTarget)}>新建任务</Button>}
          </div>
          {loading&&<p className="notice" role="status">正在读取工作区…</p>}
          {bootError&&<div className="notice danger" role="alert">{bootError} <Button onClick={()=>void bootstrap()}>重试</Button></div>}
          {page==='jobs'&&<>
            <div className="overview">
              <div className="metric"><span><CalendarClock20Regular/>已启用</span><strong>{enabled.length}</strong><small>共 {state.jobs.length} 个任务</small></div>
              <button className="metric" onClick={()=>setPage('runs')}><span><Clock20Regular/>执行中</span><strong>{running.length}</strong><small>查看运行记录</small></button>
              <button className="metric" onClick={()=>setPage('quota')}><span><Flash20Regular/>等待额度</span><strong>{state.gates.length+state.triggers.filter(t=>t.status.startsWith('waiting')).length}</strong><small>查看额度与触发</small></button>
            </div>
            <section className="panel jobs-panel" aria-label="任务列表">
              <div className="section-bar row spread"><div className="row"><h2>任务列表</h2><span className="count">{state.jobs.length}</span></div>
                <div className="row"><div className="search"><Search20Regular/><input aria-label="搜索任务" placeholder="搜索任务或目录" value={search} onChange={e=>setSearch(e.target.value)}/></div>
                  <Switch label="仅已启用" checked={onlyEnabled} onChange={(_,data)=>setOnlyEnabled(data.checked)}/></div>
              </div>
              <div className="job-table" role="table" aria-label="已配置任务">
                <div className="table-row table-head" role="row">{['任务','触发方式','同步状态','启用','操作'].map(value=><div role="columnheader" key={value}>{value}</div>)}</div>
                {shown.map(({job,schedulerState,schedulerError})=><div className="table-row" role="row" key={job.id}>
                  <div role="cell" className="job-name"><button className="text-link" disabled={!!editor} onClick={event=>edit(job,event.currentTarget)}>{job.name}</button><small title={job.cwd}>{job.cwd}</small></div>
                  <div role="cell"><strong>{modes[job.triggerMode]}</strong><small>{job.triggerMode==='quota'?(job.quota.kind==='on_reset'?'窗口重置后':'剩余 ≥ '+job.quota.remainingPercent+'%'):
                    ({once:'单次',daily:'每天',weekly:'每周'}[job.schedule.kind]+' · '+job.schedule.localStart.replace('T',' '))}</small></div>
                  <div role="cell" title={schedulerError??undefined}><Badge value={schedulerState}/>{state.runs.some(run=>run.jobId===job.id&&run.status==='uncertain')&&<Badge value="uncertain"/>}</div>
                  <div role="cell"><Switch aria-label={'启用 '+job.name} checked={job.enabled} disabled={rowBusy===job.id||editor?.id===job.id} onChange={async(_,data)=>{
                    setRowBusy(job.id);try{const row=await invoke<JobRow>('jobs.setEnabled',{id:job.id,enabled:data.checked});updateRow(row);
                      if(row.schedulerError) setToast(row.schedulerError);}catch(e){setToast((e as Error).message);}finally{setRowBusy('');}
                  }}/></div>
                  <div className="row job-actions" role="cell">
                    <Button appearance="subtle" icon={<Play20Regular/>} aria-label={'运行 '+job.name}
                      onClick={()=>void action('jobs.runNow',{id:job.id},'运行请求已提交')}/>
                    <Button appearance="subtle" icon={<ChevronRight20Regular/>} aria-label={'编辑 '+job.name} disabled={!!editor} onClick={event=>edit(job,event.currentTarget)}/>
                  </div>
                </div>)}
              </div>
              {shown.length===0&&<div className="empty-state"><div className="empty-mark"><CalendarClock20Regular/></div><h3>{state.jobs.length?'没有匹配的任务':'还没有配置任务'}</h3>
                <p>{state.jobs.length?'试试其他搜索条件。':'选择工作目录和触发条件，开始第一次自动运行。'}</p>
                {!state.jobs.length&&!bootError&&<Button icon={<Add20Regular/>} disabled={loading||!!editor} onClick={event=>edit(newJob(),event.currentTarget)}>创建任务</Button>}
              </div>}
            </section>
            {state.runs[0]&&<button className="panel recent-strip" onClick={()=>{setSelection(state.runs[0].id);setPage('runs');}}>
              <span><Clock20Regular/>上次运行</span><strong>{state.runs[0].jobName}</strong><span>{status(state.runs[0].status)} · {date(state.runs[0].startedAt)}</span><ChevronRight20Regular/>
            </button>}
          </>}
          {page==='runs'&&<RunPage runs={state.runs} selection={selection} setSelection={setSelection} action={action}/>}
          {page==='quota'&&<QuotaPage state={state} notice={setToast}/>}
          {page==='doctor'&&<DoctorPage notice={setToast} onReport={setReport}/>}
          {page==='settings'&&<SettingsPage settings={state.settings} save={async settings=>{
            const updated=await invoke<State['settings']>('settings.save',{settings}).catch(e=>{setToast(e.message);return null;});
            if(updated){setState(old=>({...old,settings:updated}));setToast('设置已保存');}
          }}/>}
        </main>
        {toast&&<div className="toast" role="status">{toast}<Button appearance="subtle" aria-label="关闭通知" onClick={()=>setToast('')}>×</Button></div>}
      </div>
      {editor&&<div className="editor-pane">
        <JobEditor initial={editor} snapshot={state.quota} uncertain={state.runs.some(run=>run.jobId===editor.id&&run.status==='uncertain')}
          close={closeEditor} notify={setToast} save={async(job,confirmDanger)=>{const row=await invoke<JobRow>('jobs.save',{job,confirmDanger});updateRow(row);return row;}}
          remove={async id=>{await invoke('jobs.delete',{id});setState(old=>({...old,jobs:old.jobs.filter(row=>row.job.id!==id)}));}}/>
      </div>}
    </div>
  </FluentProvider>;
}
createRoot(document.getElementById('root')!).render(<App/>);
