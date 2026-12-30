export type Schedule = {kind: 'once' | 'daily' | 'weekly'; localStart: string; days: number[] | null; catchUpSec: number};
export type QuotaConfig = {
  limitId: string | null; window: 'primary' | 'secondary' | 'both'; kind: 'on_reset' | 'remaining_at_least';
  remainingPercent: number; delayAfterResetSec: number; requireOrdinaryUsage: boolean;
  fireOncePerWindow: boolean; cooldownSec: number; catchUpWindowSec: number; maxWaitSec: number;
  onQuotaUnknown: 'wait' | 'skip'; onInsufficient: 'wait' | 'skip';
};
export type Job = {
  id: string; name: string; enabled: boolean; triggerMode: 'schedule' | 'quota' | 'schedule_with_quota_gate';
  schedule: Schedule; quota: QuotaConfig; cwd: string; prompt: string; model: string | null; effort: string | null;
  approvalPolicy: string; sandbox: string; threadPolicy: string;
  visibility: string; targetThreadId?: string | null; revision?: string;
};
export type JobRow = {job: Job; schedulerState: string; schedulerError: string | null; threadId: string | null; updatedAt: number};
export type ModelInfo = {id: string; name: string; description: string; isDefault: boolean};
export type ThreadChoice = {id: string; title: string; cwd: string | null; updatedAt: number | null; status: string | null};
export type ThreadPage = {data: ThreadChoice[]; nextCursor: string | null};
export type Run = {
  id: string; jobId: string; jobName: string; source: string; status: string; slotEpoch: number | null;
  startedAt: number; finishedAt: number | null; threadId: string | null; turnId: string | null; error: string | null;
  tokens: number | null; durationMs: number | null; parentRunId: string | null; late: boolean; cancelRequested: boolean;
  canRetry?: boolean;
};
export type QuotaWindow = {usedPercent: number; resetsAt: number; windowDurationMins: number};
export type Bucket = {primary: QuotaWindow | null; secondary: QuotaWindow | null; hasCredits: boolean | null;
  creditsBalance: string | null; rateLimitReachedType: string | null; spendControlReached: boolean | null; individualRemaining: number | null};
export type Snapshot = {fetchedAt: number; status: string; ordinaryUsageAllowed: boolean | null; buckets: Record<string, Bucket>};
export type Trigger = {jobId: string; dueEpoch: number | null; nextCheckAt: number; status: string; reason: string | null};
export type Gate = {jobId: string; slotEpoch: number; deadline: number};
export type Settings = {theme: 'system' | 'light' | 'dark'; enginePath: string | null; retentionDays: number; keepRuns: number;
  reconcileOnStartup: boolean; language: 'zh-CN'};
export type State = {jobs: JobRow[]; runs: Run[]; quota: Snapshot | null; triggers: Trigger[]; gates: Gate[]; settings: Settings};
export type Theme = {dark: boolean; highContrast: boolean};
export type SchedulerReport = {folder: string; items: {name: string; status: string; detail: string | null}[]; legacy: string[]; available: boolean};
export type DoctorReport = {time: number; checks: {name: string; status: string; detail: string}[]; scheduler: SchedulerReport | null};
export type LogEvent = {id: string; text: string; reset: boolean};
export const defaults: Settings = {theme: 'system', enginePath: null, retentionDays: 90, keepRuns: 30, reconcileOnStartup: true, language: 'zh-CN'};
export const empty: State = {jobs: [], runs: [], quota: null, triggers: [], gates: [], settings: defaults};
export const modes = {schedule: '按时间', quota: '按额度', schedule_with_quota_gate: '时间 + 额度'};
export const labels: Record<string, string> = {
  schedule: '计划', quota: '额度', manual: '手动', registered: '已同步', pending: '待同步', error: '错误',
  expired: '已到期', inactive: '未注册', completed: '已完成', starting: '启动中', running: '运行中', blocked: '已阻止',
  cancelled: '已取消', interrupted: '已中断', failed: '失败', uncertain: '待核对', skipped_quota: '额度跳过', quota_exhausted: '额度不足',
  skipped_missed: '错过时段', waiting_quota: '等待额度', waiting_reset: '等待重置', auth_required: '需要登录',
  unknown: '未知', ok: '正常', review: '需检查', unmanaged: '外部任务', drift: '配置偏移', orphan: '孤立任务',
  removed: '已移除', missing: '缺失', busy: '忙碌', ready: '条件满足', stale: '已过期', waiting: '等待条件',
  launching: '交接中', cooldown: '冷却中', fired: '本窗口已触发', clock_error: '需要校时', configured: '已配置',
  unavailable: '不可用'
};
export const status = (value: string) => labels[value] ?? value;
export const date = (epoch: number | null | undefined) => epoch && epoch < 253402300000
  ? new Intl.DateTimeFormat('zh-CN', {month:'2-digit',day:'2-digit',hour:'2-digit',minute:'2-digit',hour12:false}).format(epoch * 1000) : '—';
export const active = (run: Run) => ['starting','running','waiting_quota'].includes(run.status);
export function newJob(): Job {
  const now = new Date(Date.now() + 3 * 60000); now.setSeconds(0, 0);
  const local = new Date(now.getTime() - now.getTimezoneOffset() * 60000).toISOString().slice(0,16);
  return {id:'', name:'', enabled:true, triggerMode:'schedule', schedule:{kind:'once',localStart:local,days:[],catchUpSec:3600},
    cwd:'', prompt:'', model:null, effort:null, approvalPolicy:'on-request', sandbox:'workspace-write',
    threadPolicy:'new', visibility:'desktop',
    quota:{limitId:null,window:'both',kind:'remaining_at_least',remainingPercent:10,delayAfterResetSec:15,
      requireOrdinaryUsage:true,fireOncePerWindow:true,cooldownSec:3600,catchUpWindowSec:3600,maxWaitSec:86400,
      onQuotaUnknown:'wait',onInsufficient:'wait'}};
}
