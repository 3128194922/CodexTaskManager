import {Button, Switch} from '@fluentui/react-components';
import {ArrowUpRight20Regular, Copy20Regular, FolderOpen20Regular} from '@fluentui/react-icons';
import {useVirtualizer} from '@tanstack/react-virtual';
import {lazy, Suspense, useEffect, useMemo, useRef, useState} from 'react';
import {copyText, invoke, listen} from './bridge';
import {Choice} from './Choice';
import {active, date, status, type LogEvent, type Run} from './types';

const errorDetails: Record<string,string> = {
  run_timeout:'达到单轮运行时限', timeout_or_shutdown:'旧版运行时限或进程停止',
  worker_shutdown:'运行进程正在关闭', requested_cancel:'用户已请求取消',
  usageLimitExceeded:'额度不足，本次运行已结束', quota_wait_ended:'旧版额度等待已结束', target_thread_unavailable:'目标会话已归档、删除或不可访问',
  thread_busy:'目标会话仍有轮次在运行'
};

const ReactMarkdown = lazy(() => import('react-markdown'));

export function Badge({value}:{value:string}) {
  return <span className={'status status-'+value}><i/>{status(value)}</span>;
}

export function RunPage({runs, selection, setSelection, action}: {
  runs:Run[]; selection:string|null; setSelection:(id:string)=>void;
  action:(method:string,params:object,success?:string)=>Promise<void>;
}) {
  const [filter,setFilter]=useState('');
  const filtered=runs.filter(run=>!filter||run.source===filter||run.status===filter);
  const selected=filtered.find(run=>run.id===selection)??filtered[0];
  return <div className="run-layout">
    <section className="panel run-list" aria-label="近期运行">
      <div className="section-bar"><h2>近期运行</h2><Choice label="筛选运行" value={filter} onChange={setFilter}
        options={ [['','全部'],['schedule','计划'],['manual','手动'],['quota','额度'],['uncertain','待核对']] }/></div>
      {!filtered.length && <p className="blank">暂无匹配的运行记录。</p>}
      {filtered.map(run=><button className={'run-row '+(run.id===selected?.id?'selected':'')} key={run.id} onClick={()=>setSelection(run.id)}>
        <span className="row spread"><strong>{run.jobName}</strong><Badge value={run.status}/></span>
        <span className="row spread muted"><span>{status(run.source)}{run.late?' · 补跑':''}</span><time>{date(run.startedAt)}</time></span>
      </button>)}
    </section>
    {selected ? <RunDetails key={selected.id} run={selected} action={action}/> : <section className="panel blank">选择运行以查看日志和回复。</section>}
  </div>;
}

function RunDetails({run,action}:{run:Run; action:(method:string,params:object,success?:string)=>Promise<void>}) {
  const [log,setLog]=useState('');
  const [final,setFinal]=useState('');
  const [error,setError]=useState('');
  const [tab,setTab]=useState<'log'|'reply'>('log');
  const [filter,setFilter]=useState('');
  const [follow,setFollow]=useState(true);
  const scroll=useRef<HTMLDivElement>(null);
  useEffect(()=>{
    let open=true; let subscribed=false;
    const buffered:LogEvent[]=[];
    const apply=(event:LogEvent)=>setLog(current=>(event.reset?event.text:current+event.text).slice(-500000));
    const stop=listen<LogEvent>('run.log',event=>{if(event.id===run.id){if(subscribed) apply(event);else buffered.push(event);}});
    invoke<LogEvent>('logs.subscribe',{id:run.id}).then(event=>{
      if(!open)return;
      if(event) apply(event); subscribed=true;
      for(const update of buffered) apply(update);
    }).catch(e=>{if(open)setError(e.message);});
    return ()=>{open=false;stop();void invoke('logs.unsubscribe',{id:run.id}).catch(()=>{});};
  },[run.id]);
  useEffect(()=>{
    let open=true;
    invoke<{final:string}>('runs.get',{id:run.id}).then(data=>{if(open)setFinal(data.final);}).catch(e=>{if(open)setError(e.message);});
    return ()=>{open=false;};
  },[run.id,run.finishedAt]);
  const lines=useMemo(()=>log.split('\n').flatMap((text,index)=>
    !filter||text.toLocaleLowerCase().includes(filter.toLocaleLowerCase())?[{text,index}]:[]),[log,filter]);
  const virtual=useVirtualizer({count:lines.length,getScrollElement:()=>scroll.current,estimateSize:()=>22,overscan:12});
  useEffect(()=>{if(tab==='log'&&follow&&lines.length&&scroll.current) virtual.scrollToIndex(lines.length-1,{align:'end'});},[follow,lines.length,tab,virtual]);
  return <section className="panel run-details">
    <div className="section-bar row spread"><div><h2>{run.jobName}</h2><div className="run-meta"><span>{date(run.startedAt)}</span><span>{status(run.source)}</span></div></div><Badge value={run.status}/></div>
    {run.status==='uncertain' && <div className="notice danger">本次运行的结果待核对，重试和此任务的自动触发已停用。</div>}
    <div className="detail-metrics"><div><small>耗时</small><strong>{run.durationMs===null?'—':(run.durationMs/1000).toFixed(1)+' 秒'}</strong></div>
      <div><small>Token</small><strong>{run.tokens?.toLocaleString()??'—'}</strong></div>
      <div><small>计划槽位</small><strong>{date(run.slotEpoch)}</strong></div></div>
    {run.error && <p className="muted run-error">{errorDetails[run.error] ?? '状态详情'} · <code>{run.error}</code></p>}
    <div className="row run-actions">
      {run.threadId && <Button icon={<ArrowUpRight20Regular/>} onClick={()=>void action('shell.openThread',{id:run.id})}>打开 Codex 会话</Button>}
      {active(run) && <Button disabled={run.cancelRequested} onClick={()=>void action('runs.cancel',{id:run.id},'取消请求已提交')}>取消运行</Button>}
      {(run.canRetry ?? ['failed','interrupted'].includes(run.status)) && <Button onClick={()=>void action('runs.retryOnce',{id:run.id},'重试已提交')}>重试一次</Button>}
      <Button icon={<FolderOpen20Regular/>} onClick={()=>void action('runs.openLogFolder',{id:run.id})}>日志目录</Button>
    </div>
    <div className="tabs" role="tablist" aria-label="运行输出">{([['log','实时日志'],['reply','最终回复']] as const).map(([key,name])=><button type="button" role="tab"
      aria-selected={tab===key} key={key} onClick={()=>setTab(key)}>{name}</button>)}</div>
    {error && <p role="alert" className="notice danger">{error}</p>}
    {tab==='log' ? <>
      <div className="row log-controls">
        <input aria-label="过滤日志" placeholder="过滤日志" value={filter} onChange={e=>setFilter(e.target.value)}/>
        <Switch label="跟随输出" checked={follow} onChange={(_,data)=>setFollow(data.checked)}/>
        <Button appearance="subtle" icon={<Copy20Regular/>} aria-label="复制日志" onClick={()=>void copyText(log).catch(e=>setError(e.message))}/>
      </div>
      <div className="log-scroll" ref={scroll} aria-label="虚拟化运行日志" tabIndex={0}>
        {!log ? <p className="muted">等待日志…</p> : <div style={{height:virtual.getTotalSize(),position:'relative'}}>
          {virtual.getVirtualItems().map(row=><div key={row.key} className="log-line" style={{top:row.start}}>
            <span>{lines[row.index].index+1}</span><code>{lines[row.index].text||' '}</code></div>)}
        </div>}
      </div>
    </> : <div className="markdown">
      {final ? <Suspense fallback={<p className="muted">正在打开回复…</p>}><ReactMarkdown skipHtml components={{img:()=>null,a:({href,children})=>href?.match(/^https?:\/\//i)
        ? <button className="text-link" onClick={()=>void action('shell.openExternal',{url:href})}>{children}</button> : <span>{children}</span>}}>{final}</ReactMarkdown></Suspense>
        : <p className="muted">暂无回复。</p>}
    </div>}
    <div className="run-ids">{run.threadId && <code>Thread {run.threadId}</code>}{run.turnId && <code>Turn {run.turnId}</code>}</div>
  </section>;
}
