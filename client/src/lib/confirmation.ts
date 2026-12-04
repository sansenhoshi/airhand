export interface Confirmation {
  title: string;
  description: string;
  confirmLabel: string;
}

type Pending = Confirmation & { finish: (confirmed: boolean) => void };
const queue: Pending[] = [];
const listeners = new Set<() => void>();
const notify = () => { for (const listener of listeners) listener(); };

export const confirmations = {
  get: (): Confirmation | null => queue[0] ?? null,
  subscribe: (listener: () => void) => {
    listeners.add(listener);
    return () => { listeners.delete(listener); };
  },
  answer: (confirmed: boolean) => {
    queue.shift()?.finish(confirmed);
    notify();
  },
};

export function confirmAction(options: Confirmation): Promise<boolean> {
  return new Promise((finish) => {
    queue.push({ ...options, finish });
    notify();
  });
}
