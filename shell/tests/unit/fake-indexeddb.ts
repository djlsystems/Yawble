// A small in-memory IndexedDB for unit tests: open (with upgradeneeded), object stores, and get / add / put / count on
// one key in a transaction. Requests answer on a later microtask, transactions complete after their requests, and a
// failed add (the key is there) aborts its transaction, as a browser does. Values are kept as they are (a CryptoKey
// cannot be structured-cloned outside a browser).

type Handler = ((this: unknown, ev: unknown) => void) | null;

class FakeRequest<T = unknown> {
  result!: T;
  error: Error | null = null;
  onsuccess: Handler = null;
  onerror: Handler = null;
  onupgradeneeded: Handler = null;
  onblocked: Handler = null;
}

class FakeTransaction {
  error: Error | null = null;
  oncomplete: Handler = null;
  onerror: Handler = null;
  onabort: Handler = null;
  private open = 0;
  private failed = false;
  constructor(private db: FakeDb, private name: string) {}
  objectStore(name: string) {
    if (name !== this.name || !this.db.stores.has(name)) throw new Error(`NotFoundError: no store ${name}`);
    const data = this.db.stores.get(name)!;
    const run = <T>(fn: () => T): FakeRequest<T> => {
      const r = new FakeRequest<T>();
      this.open++;
      queueMicrotask(() => {
        try { r.result = fn(); r.onsuccess?.call(r, {}); } catch (e) {
          r.error = e as Error; this.failed = true; this.error = e as Error; r.onerror?.call(r, {});
        }
        if (--this.open === 0) queueMicrotask(() => this.end());
      });
      return r;
    };
    return {
      get: (key: string) => run(() => data.get(key)),
      count: (key: string) => run(() => (data.has(key) ? 1 : 0)),
      put: (value: unknown, key: string) => run(() => { data.set(key, value); return key; }),
      add: (value: unknown, key: string) => run(() => {
        if (data.has(key)) throw Object.assign(new Error('ConstraintError: the key is there'), { name: 'ConstraintError' });
        data.set(key, value);
        return key;
      }),
    };
  }
  private end() {
    if (this.failed) { this.onerror?.call(this, {}); this.onabort?.call(this, {}); } else this.oncomplete?.call(this, {});
  }
}

class FakeDb {
  stores = new Map<string, Map<string, unknown>>();
  closed = false;
  objectStoreNames = { contains: (n: string) => this.stores.has(n) };
  createObjectStore(name: string) { this.stores.set(name, new Map()); }
  transaction(name: string, _mode: string) { return new FakeTransaction(this, name); }
  close() { this.closed = true; }
}

export class FakeIndexedDB {
  dbs = new Map<string, FakeDb>();
  opened: string[] = [];
  open(name: string, _version?: number) {
    this.opened.push(name);
    const r = new FakeRequest<FakeDb>();
    queueMicrotask(() => {
      let db = this.dbs.get(name);
      const fresh = !db;
      if (!db) { db = new FakeDb(); this.dbs.set(name, db); }
      r.result = db;
      if (fresh) r.onupgradeneeded?.call(r, {});
      r.onsuccess?.call(r, {});
    });
    return r;
  }
  /** What is stored, for the test to look at. */
  value(db: string, store: string, key: string): unknown {
    return this.dbs.get(db)?.stores.get(store)?.get(key);
  }
  asFactory(): IDBFactory { return this as unknown as IDBFactory; }
}

/** An IndexedDB that refuses, as an opaque origin's does. */
export const refusingIndexedDB = {
  open() { throw Object.assign(new Error('SecurityError: access to IndexedDB is denied in this context'), { name: 'SecurityError' }); },
} as unknown as IDBFactory;
