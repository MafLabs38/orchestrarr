import { type QueryClient, useInfiniteQuery, useMutation, useQueryClient } from '@tanstack/react-query';

import sendJson from 'Helpers/Hooks/sendJson';
import useApiQuery, { getJson, refreshIntervalMs } from 'Helpers/Hooks/useApiQuery';
import { systemStatusPath } from 'System/useSystemStatus';
import type { HistoryReport, HistoryState, ProblemRow, ProblemsReport } from 'typings/api';

export const problemsPath = '/api/v1/problems';
export const historyPath = '/api/v1/problems/history';

// While the pull requests of some application are still being read, read again soon to get them
const pendingIntervalMs = 3000;

export function intervalFor(report: ProblemsReport | undefined): number {
  return report?.rows.some((row) => row.kind === 'pullRequestsNotRead') ? pendingIntervalMs : refreshIntervalMs;
}

// A decision to take: not validated (in the line or in process), and not done lately (ADR 0056)
// A decision to take is one that can be taken: a row that nothing can act on is said in the bell instead (the maintainer, 2026-11-26: a line that cannot be ticked has nothing to do in a table of decisions)
export function isToTake(row: ProblemRow): boolean {
  return !row.inProgress && !row.recentlyDone && !row.proven && row.goesUpTo !== 'noAction';
}

export default function useProblems() {
  return useApiQuery<ProblemsReport>(problemsPath, { refetchInterval: intervalFor });
}

// Reads the source again now, instead of waiting for the cache (the server still spaces its reads, to protect the source)
export function useRefreshProblems() {
  const queryClient = useQueryClient();
  return useMutation({
    mutationFn: () => getJson<ProblemsReport>(`${problemsPath}?refresh=true`),
    onSuccess: (report) => {
      queryClient.setQueryData([problemsPath], report);
      return queryClient.invalidateQueries({ queryKey: [systemStatusPath] });
    },
  });
}

// Sets rows aside: what the operator saw is sent back (the identifier and the description), and the server refuses a row that has changed since.
export function useSkipProblems() {
  const queryClient = useQueryClient();
  return useMutation({
    mutationFn: (rows: ProblemRow[]) =>
      sendJson<{ skipped: number }>('POST', `${problemsPath}/skip`, {
        rows: rows.map((row) => ({ id: row.id, description: row.description })),
      }),
    onSettled: () => invalidateProblems(queryClient),
  });
}

export function useUnskip() {
  const queryClient = useQueryClient();
  return useMutation({
    mutationFn: (id: number) => sendJson<undefined>('POST', `${problemsPath}/unskip`, { id }),
    onSettled: () => invalidateProblems(queryClient),
  });
}

// The table, its tabs and the history all start with the same path
function invalidateProblems(queryClient: QueryClient) {
  return queryClient.invalidateQueries({ predicate: ({ queryKey }) => String(queryKey[0]).startsWith(problemsPath) });
}

// The history, a page at a time: the oldest lines are read only when asked for
export function useHistory(state: HistoryState | null) {
  return useInfiniteQuery({
    queryKey: [historyPath, state],
    queryFn: ({ pageParam }) => {
      const query = new URLSearchParams();
      if (state) {
        query.set('state', state);
      }
      if (pageParam !== null) {
        query.set('before', String(pageParam));
      }
      const text = query.toString();
      return getJson<HistoryReport>(text ? `${historyPath}?${text}` : historyPath);
    },
    initialPageParam: null as number | null,
    getNextPageParam: (last) => last.next,
  });
}
