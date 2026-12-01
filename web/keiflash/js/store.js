/**
 * @file Backups of whole ECMs, kept in this browser (IndexedDB). A flash
 * outside recovery needs one for the connected ECM first.
 */

const DB = 'keiflash', STORE = 'backups';

function db() {
  return new Promise((res, rej) => {
    const r = indexedDB.open(DB, 1);
    r.onupgradeneeded = () => r.result.createObjectStore(STORE, {keyPath: 'id', autoIncrement: true});
    r.onsuccess = () => res(r.result);
    r.onerror = () => rej(r.error);
  });
}

async function tx(mode, fn) {
  const d = await db();
  return new Promise((res, rej) => {
    const t = d.transaction(STORE, mode), s = t.objectStore(STORE);
    const out = fn(s);
    t.oncomplete = () => res(out?.result ?? out);
    t.onerror = () => rej(t.error);
  });
}

/** Saves a full read: {data, ecu, vin, version, sha, start}. */
export const saveBackup = b => tx('readwrite', s => s.add({...b, when: new Date().toISOString()}));

/** Every backup, newest first, without the image bytes. */
export async function listBackups() {
  const all = await tx('readonly', s => s.getAll());
  return all.map(({data, ...meta}) => ({...meta, size: data.byteLength})).sort((a, b) => b.id - a.id);
}

export const getBackup = id => tx('readonly', s => s.get(id));
/** Gives a backup a name; an empty name goes back to the default. */
export async function renameBackup(id, name) {
  const b = await getBackup(id);
  if (!b) throw new Error('that backup is gone');
  b.name = String(name || '').trim().slice(0, 80);
  if (!b.name) delete b.name;
  return tx('readwrite', s => s.put(b));
}

/** The ids of each ECM's first backup (by VIN, or by address without one). */
export function originals(list) {
  const first = new Map();
  for (const b of list) {
    const key = b.vin ? 'vin:' + b.vin : 'ecu:' + b.ecu;
    if (!first.has(key) || b.id < first.get(key)) first.set(key, b.id);
  }
  return new Set(first.values());
}

/** Deletes a backup; an ECM's first backup is never deleted. */
export async function deleteBackup(id) {
  if (originals(await listBackups()).has(id)) throw new Error("an ECM's first backup cannot be deleted");
  return tx('readwrite', s => s.delete(id));
}

/** The newest whole-ECM backup (`size` bytes) of the ECM with this VIN (or, without a VIN, at this address). */
export async function backupFor(ecu, vin, size) {
  const all = await listBackups();
  return all.find(b => (vin ? b.vin === vin : b.ecu === ecu && !b.vin) && b.start === 0 && b.size === size) || null;
}
