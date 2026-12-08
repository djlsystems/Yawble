import type { ElectronApplication } from '@playwright/test';

/**
 * The buttons of the app's quit question (src/main/hostTaskWait.ts quitQuestion) that quit without waiting, in the
 * order they are preferred: Quit (agents working), Quit now (the host runs could not be read), Stop them and quit
 * (host runs listed). Never Keep running, Cancel or Wait until they finish: those keep the app open.
 */
export const QUIT_BUTTONS: readonly string[] = ['Quit', 'Quit now', 'Stop them and quit'];

/** How long a close may take before the app's main process is killed (the core then exits on its stdin closing). */
export const CLOSE_GRACE_MS = 20_000;

type CloseableApp = Pick<ElectronApplication, 'evaluate' | 'close' | 'process'>;

/**
 * Closes the app the way a person quitting it would, answering its quit question. ElectronApplication.close() calls
 * app.quit(); while an agent is still working (a run-until-stopped fake run) the app asks first, in a native message box
 * no test can press, and close() would wait for ever. The core removes its own IPC folder ($XDG_RUNTIME_DIR/yawble-XXXXXX)
 * when it exits on its stdin closing, which a killed process group never does. So: the main process answers the quit
 * question with Quit; and should the close still not end within graceMs (the main process is stuck), only the main
 * process is killed, never the core, which then exits on its own and removes its folder.
 */
export async function closeApp(app: CloseableApp, graceMs = CLOSE_GRACE_MS): Promise<'closed' | 'killed' | 'gone'> {
  const closed = (async () => {
    await app.evaluate(({ dialog }, quitButtons) => {
      const ask = dialog.showMessageBox.bind(dialog);
      const answer = (async (...args: unknown[]) => {
        const options = (args.length > 1 ? args[1] : args[0]) as { buttons?: string[] } | undefined;
        const buttons = options?.buttons ?? [];
        for (const label of quitButtons) {
          const response = buttons.indexOf(label);
          if (response >= 0) return { response, checkboxChecked: false };
        }
        return (ask as (...a: unknown[]) => Promise<unknown>)(...args);
      }) as unknown as typeof dialog.showMessageBox;
      dialog.showMessageBox = answer;
    }, QUIT_BUTTONS).catch(() => { /* the main process is gone already: close() below says so */ });
    await app.close();
    return 'closed' as const;
  })();
  let timer: ReturnType<typeof setTimeout> | undefined;
  const late = new Promise<'late'>((resolve) => { timer = setTimeout(() => resolve('late'), graceMs); });
  try {
    if ((await Promise.race([closed, late])) === 'closed') return 'closed';
  } finally {
    clearTimeout(timer);
  }
  closed.catch(() => { /* the connection closes with the killed process */ });
  const main = app.process();
  if (main.exitCode !== null || main.signalCode !== null) return 'gone';
  const exited = new Promise<void>((resolve) => main.once('exit', () => resolve()));
  main.kill('SIGKILL');
  await exited;
  return 'killed';
}
