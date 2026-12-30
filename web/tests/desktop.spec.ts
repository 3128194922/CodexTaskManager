import {expect,test,type Page} from '@playwright/test';
import {defaults,newJob,type Job,type JobRow,type Run,type State} from '../src/types';

const now=Math.floor(Date.now()/1000);
const initial=newJob();
const jobs:JobRow[]=[
  {job:{...initial,id:'f451ddaa-02f0-4eb8-b9cb-e3ff99a3080d',name:'每日构建检查',model:'GPT-6.2 Sol',cwd:'E:\\Projects\\Build',prompt:'检查构建状态。',schedule:{...initial.schedule,kind:'daily'}},schedulerState:'registered',schedulerError:null,threadId:null,updatedAt:now},
  {job:{...initial,id:'4c69439e-610b-4c7f-8d3f-dcdf6b1dc044',name:'工作区待办核查',triggerMode:'quota',enabled:false,cwd:'E:\\Projects\\Workspace',prompt:'检查待办。'},schedulerState:'inactive',schedulerError:null,threadId:null,updatedAt:now},
  {job:{...initial,id:'7b70a18b-6c87-4c5f-9c1d-8ca6dbbfabe5',name:'依赖变更审计',triggerMode:'schedule_with_quota_gate',cwd:'E:\\Projects\\Dependencies',prompt:'审计依赖变更。'},schedulerState:'registered',schedulerError:null,threadId:null,updatedAt:now}
];
const run:Run={id:'435859bd-284f-43d9-8e22-f127a34bfcdf',jobId:jobs[0].job.id,jobName:jobs[0].job.name,source:'schedule',
  status:'completed',slotEpoch:now-2700,startedAt:now-2700,finishedAt:now-2692,threadId:'6674a607-2703-408d-ad49-09cc69e76eec',
  turnId:null,error:null,tokens:849,durationMs:8048,parentRunId:null,late:false,cancelRequested:false};

async function mount(page:Page,dark=false) {
  const snapshot={fetchedAt:now,status:'ok',ordinaryUsageAllowed:true,buckets:{codex:{
    primary:{usedPercent:24,resetsAt:now+4600,windowDurationMins:300},secondary:{usedPercent:60,resetsAt:now+500000,windowDurationMins:10080},
    hasCredits:false,creditsBalance:'0',rateLimitReachedType:null,spendControlReached:false,individualRemaining:null
  }}};
  const state:State={jobs,runs:[run],quota:snapshot,triggers:[],gates:[{jobId:jobs[2].job.id,slotEpoch:now-400,deadline:now+12400}],settings:defaults};
  await page.addInitScript(({state,dark})=>{
    const bus=new EventTarget();
    const local=structuredClone(state);
    const post=(data:unknown)=>bus.dispatchEvent(new MessageEvent('message',{data}));
    let lastConfirmation=false;
    let savedThread: string | null | undefined;
    const host={
      addEventListener:bus.addEventListener.bind(bus),
      postMessage(request: {id:string;method:string;params:Record<string,unknown>}) {
        const {method,id,params}=request;
        let data:unknown=true;
        switch(method) {
          case 'app.bootstrap': data={state:local,theme:{dark,highContrast:false}};break;
          case 'jobs.save': {
            const job=params.job as Job;
            lastConfirmation=params.confirmDanger===true;
            savedThread=job.targetThreadId;
            if(job.sandbox==='danger-full-access'&&job.approvalPolicy==='never'&&!lastConfirmation) throw Error('missing confirmation');
            const updated={job:{...job,id:job.id||crypto.randomUUID()},schedulerState:'registered',schedulerError:null,threadId:null,updatedAt:123};
            local.jobs=[updated,...local.jobs.filter(item=>item.job.id!==updated.job.id)];
            data=updated;
            break;
          }
          case 'jobs.delete': local.jobs=local.jobs.filter(item=>item.job.id!==params.id); break;
          case 'settings.save': local.settings=params.settings as State['settings'];data=local.settings;break;
          case 'models.list': data=[
            {id:'gpt-6.3-astra',name:'GPT-6.3-Astra',description:'Our most capable and intuitive model.',isDefault:true},
            {id:'gpt-6.2-sol',name:'GPT-6.2-Sol',description:'Fast, go-to model for coding and everyday work.',isDefault:false}
          ];break;
          case 'quota.read': case 'quota.latest': data={snapshot:local.quota,history:[local.quota]}; break;
          case 'threads.list': data={data:[{id:'7182ca09-4233-4165-9191-92e6126e9021',title:'额度中断的会话',
            cwd:'E:\\Projects\\Existing',updatedAt:123,status:'systemError'}],nextCursor:null};break;
          case 'runs.get': data={run:local.runs[0],final:'## 检查完成\n<script>window.UNSAFE = true</script>\n[安全链接](https://example.com)\n<img src="https://example.com/image.png">'};break;
          case 'logs.subscribe':
            data={id:params.id,text:Array.from({length:2500},(_,i)=>'日志记录 '+(i+1)).join('\n'),reset:true};break;
          case 'doctor.run': data={time:123,checks:[{name:'engine',status:'ok',detail:'codex fixture'}],scheduler:{folder:'\\CodexTaskManager',items:[],legacy:[],available:true}};break;
        }
        queueMicrotask(()=>post({type:'result',id,ok:true,data}));
      }
    };
    Object.defineProperty(window.chrome??(window.chrome={}), 'webview', {configurable:true,value:host});
    Object.defineProperty(window,'ctmConfirmed',{get:()=>lastConfirmation});
    Object.defineProperty(window,'ctmSavedThread',{get:()=>savedThread});
  },{state,dark});
  const external:string[]=[];
  const errors:string[]=[];
  page.on('request',request=>{if(!request.url().startsWith('http://127.0.0.1:4317'))external.push(request.url());});
  page.on('pageerror',error=>errors.push(error.message));
  page.on('console',message=>{if(message.type()==='error')errors.push(message.text());});
  await page.goto('/');
  await expect(page.getByRole('heading',{name:'任务',exact:true})).toBeVisible();
  await expect(page.getByRole('button',{name:'每日构建检查',exact:true})).toBeVisible();
  return {external,errors};
}

async function selectChoice(page:Page,label:string,option:string) {
  await page.getByRole('combobox',{name:label,exact:true}).click();
  await page.getByRole('option',{name:option,exact:true}).click();
}

test('任务编辑、权限确认、筛选和主题',async({page},info)=>{
  const {errors,external}=await mount(page);
  await page.screenshot({path:info.outputPath('jobs-light.png'),animations:'disabled'});
  await page.getByRole('button',{name:'新建任务',exact:true}).click();
  await page.getByRole('textbox',{name:'任务名称'}).fill('验收任务');
  await page.getByPlaceholder('E:\\Projects\\MyWorkspace').fill('E:\\Projects\\Acceptance');
  await page.getByRole('button',{name:'下一步'}).click();
  await page.getByRole('textbox',{name:'任务提示词'}).fill('验收任务提示词');
  await page.getByRole('button',{name:'下一步'}).click();
  await selectChoice(page,'触发方式','时间 + 额度');
  await expect(page.getByLabel('额度不足')).toBeVisible();
  await page.getByRole('button',{name:'下一步'}).click();
  await selectChoice(page,'沙箱','danger-full-access');
  await selectChoice(page,'审批策略','never');
  await expect(page.getByRole('button',{name:'保存任务'})).toBeDisabled();
  await page.getByRole('checkbox',{name:'我确认启用此权限组合'}).check();
  await page.getByRole('button',{name:'保存任务'}).click();
  await expect(page.getByRole('button',{name:'验收任务',exact:true})).toBeVisible();
  await expect.poll(()=>page.evaluate(()=>Object.getOwnPropertyDescriptor(window,'ctmConfirmed')?.get?.())).toBe(true);
  await page.getByRole('textbox',{name:'搜索任务'}).fill('验收');
  await expect(page.getByRole('button',{name:'每日构建检查',exact:true})).toHaveCount(0);
  await page.getByRole('textbox',{name:'搜索任务'}).clear();
  await page.getByRole('button',{name:'切换深色'}).click();
  await expect(page.locator('.shell')).toHaveClass(/dark/);
  await page.screenshot({path:info.outputPath('jobs-dark.png'),animations:'disabled'});
  expect(errors).toEqual([]);
  expect(external).toEqual([]);
});

test('编辑区与工作区并排，菜单随主题更新',async({page},info)=>{
  await page.setViewportSize({width:960,height:640});
  const {errors,external}=await mount(page,true);
  const newTask=page.getByRole('button',{name:'新建任务',exact:true});
  await newTask.click();
  const editor=page.getByRole('region',{name:'新建任务'});
  const table=page.getByRole('table',{name:'已配置任务'});
  await expect(editor).toBeVisible();
  await expect(table).toBeVisible();
  await expect(page.getByRole('navigation',{name:'主导航'}).getByRole('button',{name:'任务',exact:true})).toBeVisible();
  const panelBounds=(await editor.boundingBox())!;
  const tableBounds=(await table.boundingBox())!;
  expect(tableBounds.x+tableBounds.width).toBeLessThanOrEqual(panelBounds.x);
  expect(await page.evaluate(()=>document.documentElement.scrollWidth)).toBeLessThanOrEqual(960);

  const effort=editor.getByRole('combobox',{name:'推理强度'});
  await effort.click();
  const listbox=page.getByRole('listbox');
  await expect(listbox).toHaveCSS('background-color','rgb(24, 38, 56)');
  await expect(listbox.getByRole('option',{name:'high',exact:true})).toHaveCSS('color','rgb(234, 241, 251)');
  await page.screenshot({path:info.outputPath('editor-dark.png'),animations:'disabled'});
  await listbox.getByRole('option',{name:'high',exact:true}).click();
  await expect(effort).toHaveText('high');

  const search=page.getByRole('textbox',{name:'搜索任务'});
  await search.fill('构建');
  await expect(table.getByRole('row')).toHaveCount(2);
  await search.clear();
  await page.getByRole('button',{name:'切换浅色'}).click();
  await expect(page.locator('html')).toHaveAttribute('data-theme','light');
  await expect(effort).toHaveText('high');
  await effort.click();
  await expect(listbox).toHaveCSS('background-color','rgb(255, 255, 255)');
  await expect(listbox.getByRole('option',{name:'medium',exact:true})).toHaveCSS('color','rgb(36, 36, 36)');
  await listbox.getByRole('option',{name:'使用模型默认值',exact:true}).click();
  await expect(effort).toHaveText('使用模型默认值');
  await effort.press('ArrowDown');
  await expect(listbox).toBeVisible();
  await effort.press('Escape');
  await expect(listbox).toBeHidden();
  await expect(editor).toBeVisible();
  await effort.press('Escape');
  await expect(editor).toBeHidden();
  await expect(newTask).toBeFocused();
  expect(errors).toEqual([]);
  expect(external).toEqual([]);
});

test('模型从可用列表选择，旧模型不可用时提示',async({page})=>{
  const {errors,external}=await mount(page);
  await page.getByRole('button',{name:'每日构建检查',exact:true}).click();
  const editor=page.getByRole('region',{name:'编辑任务'});
  const model=editor.getByRole('combobox',{name:'模型',exact:true});
  await expect(editor.getByText('当前模型不在可用列表，请重新选择。')).toBeVisible();
  await expect(model).toHaveText('GPT-6.2 Sol（不可用）');
  await model.click();
  await page.getByRole('option',{name:'GPT-6.2-Sol',exact:true}).click();
  await expect(model).toHaveText('GPT-6.2-Sol');
  await expect(editor.getByText('Fast, go-to model for coding and everyday work.')).toBeVisible();
  await page.getByRole('button',{name:'关闭编辑'}).click();
  await page.getByRole('button',{name:'新建任务',exact:true}).click();
  const created=page.getByRole('region',{name:'新建任务'});
  const createdModel=created.getByRole('combobox',{name:'模型',exact:true});
  await expect(createdModel).toHaveText('使用 Codex 当前配置');
  await createdModel.click();
  await page.getByRole('option',{name:'GPT-6.3-Astra',exact:true}).click();
  await expect(createdModel).toHaveText('GPT-6.3-Astra');
  expect(errors).toEqual([]);
  expect(external).toEqual([]);
});

test('选择未归档会话并保存为任务目标',async({page})=>{
  await mount(page);
  await page.getByRole('button',{name:'新建任务',exact:true}).click();
  await page.getByRole('textbox',{name:'任务名称'}).fill('额度恢复时发送新提示');
  await page.getByRole('button',{name:'提示词',exact:true}).click();
  await page.getByRole('textbox',{name:'任务提示词'}).fill('从上次中断处继续，先检查现有进度。');
  await page.getByRole('button',{name:'权限与会话'}).click();
  await selectChoice(page,'会话策略','选择未归档会话');
  await page.getByRole('button',{name:'保存任务'}).click();
  await expect(page.getByRole('alert')).toHaveText('请选择一个未归档会话。');
  await page.getByRole('combobox',{name:'目标会话'}).click();
  await page.getByRole('option',{name:/额度中断的会话/}).click();
  await page.getByRole('button',{name:'保存任务'}).click();
  await expect(page.getByRole('button',{name:'额度恢复时发送新提示',exact:true})).toBeVisible();
  expect(await page.evaluate(()=>Object.getOwnPropertyDescriptor(window,'ctmSavedThread')?.get?.()))
    .toBe('7182ca09-4233-4165-9191-92e6126e9021');
});

test('2500 行日志虚拟化、过滤与 Markdown 安全',async({page},info)=>{
  const {errors,external}=await mount(page,true);
  await page.getByRole('button',{name:'运行记录',exact:true}).click();
  const log=page.getByRole('region',{name:'虚拟化运行日志'});
  await expect(page.locator('.log-line').first()).toBeVisible();
  expect(await page.locator('.log-line').count()).toBeLessThan(70);
  await page.getByRole('textbox',{name:'过滤日志'}).fill('日志记录 1723');
  await expect(page.getByText('日志记录 1723',{exact:true})).toBeVisible();
  await page.getByRole('textbox',{name:'过滤日志'}).clear();
  await page.screenshot({path:info.outputPath('run-log.png'),animations:'disabled'});
  await page.getByRole('tab',{name:'最终回复'}).click();
  await expect(page.getByRole('heading',{name:'检查完成'})).toBeVisible();
  await expect(page.getByRole('button',{name:'安全链接'})).toBeVisible();
  expect(await page.locator('.markdown img').count()).toBe(0);
  expect(await page.evaluate(()=>Object.hasOwn(window,'UNSAFE'))).toBe(false);
  expect(await log.count()).toBe(0);
  expect(errors).toEqual([]);
  expect(external).toEqual([]);
});

for(const scale of [1.25,1.5]) {
  test.describe('缩放 '+scale,()=>{
    test.use({viewport:{width:960,height:640},deviceScaleFactor:scale});
    test('额度、诊断、设置与键盘导航',async({page},info)=>{
      const {errors,external}=await mount(page);
      await page.keyboard.press('Tab');
      await expect(page.locator(':focus')).toHaveCount(1);
      await page.getByRole('button',{name:'额度',exact:true}).click();
      await expect(page.getByRole('heading',{name:'主窗口'})).toBeVisible();
      await expect(page.getByText('76%',{exact:true})).toBeVisible();
      await page.screenshot({path:info.outputPath('quota.png'),animations:'disabled'});
      await page.getByRole('button',{name:'诊断',exact:true}).click();
      await page.getByRole('button',{name:'运行诊断',exact:true}).click();
      await expect(page.getByText('codex fixture')).toBeVisible();
      await page.getByRole('button',{name:'设置',exact:true}).click();
      await expect(page.getByRole('heading',{name:'应用偏好'})).toBeVisible();
      expect(await page.evaluate(()=>document.documentElement.scrollWidth)).toBeLessThanOrEqual(960);
      expect(errors).toEqual([]);
      expect(external).toEqual([]);
    });
  });
}
