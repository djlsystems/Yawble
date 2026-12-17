import { needsYouToast, type NeedsYouNewest } from './background';

/** The part of an Electron Notification this file uses (a fake stands in for it in tests). */
export interface ToastLike {
  show(): void;
  close(): void;
  on(event: 'click', listener: () => void): unknown;
}

export type ToastFactory = (opts: { title: string; body: string }) => ToastLike;

/** One notification at a time: showing a new one closes the one still on screen. */
export class ToastSlot {
  private current: ToastLike | null = null;

  constructor(private readonly make: ToastFactory, private readonly onClick: () => void) {}

  show(title: string, body: string): void {
    this.close();
    const n = this.make({ title, body });
    n.on('click', this.onClick);
    this.current = n;
    n.show();
  }

  close(): void {
    const n = this.current;
    this.current = null;
    if (n) n.close();
  }

  get isShown(): boolean {
    return this.current !== null;
  }
}

const sameItem = (a: NeedsYouNewest | null | undefined, b: NeedsYouNewest | null | undefined): boolean =>
  !!a && !!b && a.kind === b.kind && a.title === b.title && (a.team ?? '') === (b.team ?? '') && (a.at ?? '') === (b.at ?? '');

/** The "Yawble needs you" notification: follows the needs-you count the tray polls. */
export class NeedsYouNotice {
  private seen: number | null = null;
  private announcedCount = 0;
  private announcedNewest: NeedsYouNewest | null = null;

  constructor(private readonly slot: ToastSlot, private readonly supported: () => boolean) {}

  /** One poll result. `focused`: the main window is in front. */
  update(needs: number, newest: NeedsYouNewest | null | undefined, focused: boolean): void {
    if (this.slot.isShown) {
      const gone = needs === 0 || (needs < this.announcedCount && !sameItem(this.announcedNewest, newest));
      if (gone) this.withdraw();
    }
    if (this.seen !== null && needs > this.seen && !focused && this.supported()) {
      this.slot.show('Yawble needs you', needsYouToast(needs, newest));
      this.announcedCount = needs;
      this.announcedNewest = newest ?? null;
    }
    this.seen = needs;
  }

  /** The main window was shown or focused. */
  windowFocused(): void {
    this.withdraw();
  }

  private withdraw(): void {
    this.slot.close();
    this.announcedCount = 0;
    this.announcedNewest = null;
  }
}
