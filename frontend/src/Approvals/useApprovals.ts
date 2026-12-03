import { useMutation, useQueryClient } from '@tanstack/react-query';

import sendJson from 'Helpers/Hooks/sendJson';
import { systemStatusPath } from 'System/useSystemStatus';

export const auditPath = '/api/v1/audit';

export function useKillSwitch() {
  const queryClient = useQueryClient();
  return useMutation({
    mutationFn: (engaged: boolean) =>
      sendJson<{ killSwitchEngaged: boolean }>('PUT', '/api/v1/safety/kill-switch', { engaged }),
    onSettled: () =>
      Promise.all([
        queryClient.invalidateQueries({ queryKey: [systemStatusPath] }),
        queryClient.invalidateQueries({ queryKey: [auditPath] }),
      ]),
  });
}
