type Callback = (payload: unknown) => void;
type WebView = {postMessage: (value: unknown) => void; addEventListener: (type: 'message', listener: (event: MessageEvent) => void) => void};
declare global { interface Window { chrome?: {webview?: WebView}; } }
const webview = window.chrome?.webview;
const topics = new Map<string, Set<Callback>>();
const pending = new Map<string, {accept: Callback; reject: (error: Error) => void; timer: number}>();
webview?.addEventListener('message', ({data}) => {
  if (data?.type === 'event' && typeof data.topic === 'string') {
    for (const callback of topics.get(data.topic) ?? []) callback(data.payload);
  } else if (data?.type === 'result' && typeof data.id === 'string') {
    const request = pending.get(data.id);
    if (!request) return;
    pending.delete(data.id); window.clearTimeout(request.timer);
    if (data.ok) request.accept(data.data); else request.reject(new Error(data.error ?? '操作失败'));
  }
});
export function invoke<T = unknown>(method: string, params: object = {}): Promise<T> {
  return new Promise((resolve, reject) => {
    if (!webview) { reject(new Error('需要在 Codex 任务管理器桌面应用中打开。')); return; }
    const id = crypto.randomUUID();
    const timer = window.setTimeout(() => {pending.delete(id); reject(new Error('宿主响应超时'));}, 90000);
    pending.set(id, {timer, accept: value => resolve(value as T), reject});
    webview.postMessage({type:'invoke',v:1,id,method,params});
  });
}
export function listen<T>(topic: string, callback: (payload: T) => void) {
  const callbacks = topics.get(topic) ?? new Set<Callback>();
  const handler: Callback = value => callback(value as T);
  callbacks.add(handler); topics.set(topic, callbacks);
  return () => {callbacks.delete(handler); if (callbacks.size === 0) topics.delete(topic);};
}
export function copyText(text: string) {
  if (navigator.clipboard?.writeText) return navigator.clipboard.writeText(text);
  return Promise.reject(new Error('系统剪贴板不可用'));
}
