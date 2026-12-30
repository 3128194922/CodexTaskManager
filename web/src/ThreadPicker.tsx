import {Button} from '@fluentui/react-components';
import {useEffect, useState} from 'react';
import {invoke} from './bridge';
import {ChoiceField} from './Choice';
import {date, type ThreadChoice, type ThreadPage} from './types';

export function ThreadPicker({value, onSelect}: {value: string | null; onSelect: (thread: ThreadChoice) => void}) {
  const [query, setQuery] = useState('');
  const [search, setSearch] = useState('');
  const [threads, setThreads] = useState<ThreadChoice[]>([]);
  const [selected, setSelected] = useState<ThreadChoice | null>(null);
  const [next, setNext] = useState<string | null>(null);
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState('');

  async function load(cursor: string | null, term = search) {
    setLoading(true);
    setError('');
    if (!cursor) { setNext(null); setThreads([]); }
    try {
      const page = await invoke<ThreadPage>('threads.list', {cursor, search: term});
      setThreads(current => cursor ? [...new Map([...current, ...page.data].map(thread => [thread.id, thread])).values()] : page.data);
      setNext(page.nextCursor);
    } catch (err) {
      setError((err as Error).message);
    } finally {
      setLoading(false);
    }
  }

  useEffect(() => { void load(null); }, []);
  const current = threads.find(thread => thread.id === value) ?? (selected?.id === value ? selected : null);
  const entries: [string, string][] = threads.map(thread => [thread.id,
    [thread.title, date(thread.updatedAt), thread.status === 'active' ? '进行中' : ''].filter(Boolean).join(' · ')]);
  if (value && !threads.some(thread => thread.id === value)) entries.unshift([value, current?.title ?? `已绑定 · ${value}`]);
  if (!value) entries.unshift(['', '选择未归档会话']);

  return <div className="form-grid">
    <div className="input-action">
      <input aria-label="搜索会话标题" placeholder="搜索会话标题" value={query} maxLength={200}
        onChange={event => setQuery(event.target.value)} onKeyDown={event => {
          if (event.key === 'Enter' && !loading) {event.preventDefault(); setSearch(query.trim()); void load(null, query.trim());}
        }}/>
      <Button disabled={loading} onClick={() => {setSearch(query.trim()); void load(null, query.trim());}}>搜索</Button>
    </div>
    <ChoiceField label="目标会话" value={value ?? ''} options={entries} onChange={id => {
      const thread = threads.find(item => item.id === id);
      if (thread) { setSelected(thread); onSelect(thread); }
    }}/>
    {current?.cwd && <small title={current.cwd}>会话目录 · {current.cwd}</small>}
    {loading && <small role="status">正在读取未归档会话…</small>}
    {error && <small role="alert">{error}</small>}
    {!loading && !error && !threads.length && <small>没有匹配的未归档会话。</small>}
    {next && <div><Button disabled={loading} onClick={() => void load(next)}>加载更多会话</Button></div>}
  </div>;
}
