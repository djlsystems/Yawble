import { base64Bytes } from '../base64';
import { clipboardImages, readDataUrl } from '../imageAttachments';

/** The core's limits for a backlog item's files (it refuses past them with the same words). */
export const MaxAttachmentBytes = 10 * 1024 * 1024;
export const MaxAttachments = 10;
export const tooLarge = (name: string) => `${name} is larger than 10 MB`;
export const tooMany = `An item holds at most ${MaxAttachments} attachments`;

/** A file read and ready to send with backlog.attach (base64, no data: prefix). */
export interface ReadyFile { name: string; size: number; base64: string; image: boolean }

const ImageExt = /\.(png|jpe?g|gif|webp|bmp|svg)$/i;
export const isImageName = (name: string) => ImageExt.test(name);

const two = (n: number) => String(n).padStart(2, '0');
/** A pasted screenshot's name: screenshot-yyyyMMdd-HHmmss.png, in local time. */
export function screenshotName(at: Date = new Date()): string {
  return `screenshot-${at.getFullYear()}${two(at.getMonth() + 1)}${two(at.getDate())}-${two(at.getHours())}${two(at.getMinutes())}${two(at.getSeconds())}.png`;
}

/** A name not among `taken`: the same name, or with -2, -3 ... before its extension. */
export function uniqueName(name: string, taken: Iterable<string>): string {
  const used = new Set([...taken].map((n) => n.toLowerCase()));
  if (!used.has(name.toLowerCase())) return name;
  const dot = name.lastIndexOf('.');
  const [stem, ext] = dot > 0 ? [name.slice(0, dot), name.slice(dot)] : [name, ''];
  for (let n = 2; ; n++) { const next = `${stem}-${n}${ext}`; if (!used.has(next.toLowerCase())) return next; }
}

/** A size as the person reads it: 512 B, 3.4 KB, 1.2 MB. */
export function formatSize(bytes: number): string {
  if (bytes < 1024) return `${bytes} B`;
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1).replace(/\.0$/, '')} KB`;
  return `${(bytes / 1024 / 1024).toFixed(1).replace(/\.0$/, '')} MB`;
}

/**
 * The images in a paste, named as attachments: a screenshot (no name of its own, or the browser's "image.png") is
 * screenshot-<when>.png. None for a text paste, which stays text.
 */
export function pastedImages(e: ClipboardEvent, at: Date = new Date()): File[] {
  return clipboardImages(e).map((f) => (f.name && f.name !== 'image.png' ? f : new File([f], screenshotName(at), { type: f.type || 'image/png' })));
}

/**
 * The files the item can still take, read as base64, checked as the core checks them: each at most 10 MB, and at most
 * 10 on the item counting the `held` names it has already. Names are made unique among them. `problem` says what was
 * left out (the last such reason).
 */
export async function readFiles(files: Iterable<File>, held: string[]): Promise<{ ready: ReadyFile[]; problem: string | null }> {
  const ready: ReadyFile[] = [];
  let problem: string | null = null;
  const taken = [...held];
  for (const f of files) {
    const name = f.name || screenshotName();
    if (f.size > MaxAttachmentBytes) { problem = tooLarge(name); continue; }
    if (taken.length >= MaxAttachments) { problem = tooMany; break; }
    const url = await readDataUrl(f);
    const unique = uniqueName(name, taken);
    taken.push(unique);
    ready.push({ name: unique, size: f.size, base64: url.slice(url.indexOf(',') + 1), image: f.type.startsWith('image/') || isImageName(unique) });
  }
  return { ready, problem };
}

const Types: Record<string, string> = {
  png: 'image/png', jpg: 'image/jpeg', jpeg: 'image/jpeg', gif: 'image/gif', webp: 'image/webp', bmp: 'image/bmp', svg: 'image/svg+xml',
  pdf: 'application/pdf', txt: 'text/plain', md: 'text/markdown', json: 'application/json', csv: 'text/csv',
};
/** The content type a stored name stands for (an unknown kind is plain bytes). */
export function typeOf(name: string): string {
  return Types[name.slice(name.lastIndexOf('.') + 1).toLowerCase()] ?? 'application/octet-stream';
}

/**
 * An image attachment's thumbnail: a data: URL, as the window's content policy allows images from data: (not blob:)
 * and the Composer's previews are shown the same way.
 */
export function thumbUrl(name: string, base64: string): string {
  return `data:${typeOf(name)};base64,${base64}`;
}

/** Saves (or opens, as the system offers) an attachment: the browser's download of a blob, under its name. */
export function saveFile(name: string, base64: string): void {
  const url = URL.createObjectURL(new Blob([base64Bytes(base64) as BlobPart], { type: typeOf(name) }));
  const a = document.createElement('a');
  a.href = url;
  a.download = name;
  a.click();
  setTimeout(() => URL.revokeObjectURL(url), 1000);
}
