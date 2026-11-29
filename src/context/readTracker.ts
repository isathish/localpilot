// What read_file has already shown in a session, so an unchanged file is not sent to the model twice (no vscode, so
// smoke tests can load it).

/** What read_file needs from the session's read history (ToolContext.reads). */
export interface ReadLedger {
  /**
   * The short result to return instead of the content when this exact range of the file was read before, the file
   * has not changed since (same `fingerprint`: mtime, size, open-editor version) and that earlier result is still in
   * the conversation. Undefined: read it.
   */
  unchanged(file: string, start: number | undefined, end: number | undefined, fingerprint: string, shown: string): string | undefined;
  /** Records that call `callId` (one of `files` files it read) returned this range of the file. */
  record(file: string, start: number | undefined, end: number | undefined, fingerprint: string, callId: string | undefined, files: number): void;
}

interface Read {
  start?: number;
  end?: number;
  fingerprint: string;
  step: number;
  callId: string;
  /** The call read this file only, so its whole result is this file's content. */
  alone: boolean;
}

/** An earlier read whose file has changed since: its result in the history is out of date. */
export interface StaleRead {
  callId: string;
  file: string;
  /** The step of the newer read. */
  step: number;
}

/**
 * One session's read history. `visible(callId)` says whether that call's result is still in the conversation in full
 * (not pruned, clamped or compacted away); only then may a repeat read point back to it.
 */
export class ReadTracker implements ReadLedger {
  /** The agent step being run (1-based), set by the loop; quoted in the "unchanged since step N" note. */
  step = 0;
  private readonly reads = new Map<string, Read[]>();
  private stale: StaleRead[] = [];

  constructor(private readonly visible: (callId: string) => boolean) {}

  unchanged(file: string, start: number | undefined, end: number | undefined, fingerprint: string, shown: string): string | undefined {
    const hit = (this.reads.get(file) ?? []).find((r) => r.start === start && r.end === end && r.fingerprint === fingerprint && this.visible(r.callId));
    if (!hit) {
      return undefined;
    }
    const range = start === undefined && end === undefined ? 'whole file' : `lines ${start ?? 1}-${end ?? 'end'}`;
    return `File: ${shown} (${range}) — unchanged since your read at step ${hit.step}; that content is above in this conversation. Use it instead of reading again.`;
  }

  record(file: string, start: number | undefined, end: number | undefined, fingerprint: string, callId: string | undefined, files: number): void {
    if (!callId) {
      return;
    }
    const list = this.reads.get(file) ?? [];
    for (const r of list) {
      if (r.fingerprint !== fingerprint && r.alone && r.callId !== callId) {
        this.stale.push({ callId: r.callId, file, step: this.step });
      }
    }
    const kept = list.filter((r) => r.fingerprint === fingerprint && !(r.start === start && r.end === end));
    kept.push({ start, end, fingerprint, step: this.step, callId, alone: files <= 1 });
    this.reads.set(file, kept.slice(-20));
    // Bounded: a session that reads thousands of files keeps the most recent ones.
    if (this.reads.size > 2000) {
      this.reads.delete(this.reads.keys().next().value!);
    }
  }

  /** Earlier reads made out of date by a newer read of a changed file, since the last call (then forgotten). */
  takeStale(): StaleRead[] {
    const out = this.stale;
    this.stale = [];
    return out;
  }
}
