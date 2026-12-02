import * as vscode from 'vscode';
import { appearanceMsg, ChatController, FromWebview, ToWebview } from './chatController';
import { currentEditor } from '../context/workspaceContext';
import { attachmentKind } from '../context/extractors';

/** File picker filters for chat attachments: every file type, plus shortcuts to documents and images. */
export const ATTACH_FILTERS: Record<string, string[]> = {
  'All files': ['*'],
  Documents: ['pdf', 'docx', 'ipynb', 'md', 'markdown', 'txt', 'csv', 'json', 'yaml', 'yml', 'html', 'xml'],
  Images: ['png', 'jpg', 'jpeg', 'gif', 'webp'],
};

/** Where the chat lives; mirrors the `localpilot.chat.location` setting. */
export type ChatLocation = 'sidebar' | 'secondarySidebar' | 'panel' | 'editor';

/** The chat and agents views exist once; VS Code moves them between containers like any other extension's views. */
export const CHAT_VIEW_ID = 'localpilot.chatView';
export const AGENTS_VIEW_ID = 'localpilot.agentsView';
/**
 * Native move destinations for `localpilot.chat.location`. The secondary-side-bar and panel containers are
 * contributed empty: they only exist so `vscode.moveViews` has somewhere to put the Chat view, and VS Code hides
 * them while nothing is inside. Moving this way is what drag-and-drop does, so *Move View*, *Reset Location*
 * and VS Code's own memory of where views live all keep working.
 */
export const CONTAINER_FOR: Record<Exclude<ChatLocation, 'editor'>, string> = {
  sidebar: 'workbench.view.extension.localpilot',
  secondarySidebar: 'workbench.view.extension.localpilot-secondary',
  panel: 'workbench.view.extension.localpilot-panel',
};

export const CHAT_LOCATIONS: { id: ChatLocation; label: string; detail: string; icon: string }[] = [
  { id: 'sidebar', label: 'Primary Side Bar', detail: 'Left, with the Explorer — under the LocalPilot activity bar icon', icon: 'layout-sidebar-left' },
  { id: 'secondarySidebar', label: 'Secondary Side Bar', detail: 'Right, where Copilot Chat lives — keeps the Explorer visible', icon: 'layout-sidebar-right' },
  { id: 'panel', label: 'Panel', detail: 'Bottom, next to the Terminal and Problems', icon: 'layout-panel' },
  { id: 'editor', label: 'Editor Area', detail: 'A tab in the main area, like a file — most room for long answers', icon: 'layout-centered' },
];

/**
 * The locations with their side spelled out for this user's layout: with `workbench.sideBar.location: right` the
 * Primary Side Bar is on the right and the Secondary on the left, and the picker must say so.
 */
export function describeChatLocations(): typeof CHAT_LOCATIONS {
  const primaryRight = vscode.workspace.getConfiguration('workbench').get<string>('sideBar.location', 'left') === 'right';
  return CHAT_LOCATIONS.map((l) => {
    if (l.id === 'sidebar') {
      return { ...l, detail: `${primaryRight ? 'Right' : 'Left'}, with the Explorer — under the LocalPilot activity bar icon`, icon: primaryRight ? 'layout-sidebar-right' : 'layout-sidebar-left' };
    }
    if (l.id === 'secondarySidebar') {
      return { ...l, detail: `${primaryRight ? 'Left' : 'Right'}, where Copilot Chat lives — keeps the Explorer visible`, icon: primaryRight ? 'layout-sidebar-left' : 'layout-sidebar-right' };
    }
    return l;
  });
}

export function getChatLocation(): ChatLocation {
  return vscode.workspace.getConfiguration('localpilot').get<ChatLocation>('chat.location', 'sidebar');
}

/** Hosts the chat UI in the sidebar view and (optionally) in editor tabs. All hosts share one controller. */
export class ChatViewProvider implements vscode.WebviewViewProvider {
  static readonly viewId = 'localpilot.chatView';
  static readonly panelViewType = 'localpilot.chatPanel';
  private view?: vscode.WebviewView;
  /** How the last Chat view went away: how long it lived and whether its UI had booted — tells a VS Code teardown from a user closing the part. */
  private lastDisposal?: { aliveMs: number; booted: boolean };
  private panels = new Set<vscode.WebviewPanel>();
  /** Webviews that dismissed their boot screen (rendered a session); a host missing here is still loading. */
  private readonly booted = new WeakSet<vscode.Webview>();

  constructor(private readonly ctx: vscode.ExtensionContext, private readonly controller: ChatController) {
    controller.onDidChangeActive((s) => {
      if (this.view) {
        this.view.description = s?.title && s.title !== 'New chat' ? s.title : undefined;
      }
      for (const p of this.panels) {
        p.title = s?.title ? `LocalPilot · ${s.title}` : 'LocalPilot Chat';
      }
    });
  }

  resolveWebviewView(view: vscode.WebviewView): void {
    this.view = view;
    this.lastDisposal = undefined;
    const resolvedAt = Date.now();
    // When the location changes, the old container's view is disposed after the new one resolved; only forget our own.
    this.wire(view.webview, () => {
      if (this.view === view) {
        this.view = undefined;
        this.lastDisposal = { aliveMs: Date.now() - resolvedAt, booted: this.booted.has(view.webview) };
      }
    }, view);
    view.onDidChangeVisibility(() => {
      if (view.visible) {
        view.webview.postMessage({ type: 'focusInput' } satisfies ToWebview).then(undefined, () => undefined);
      }
      this.controller.surfaceVisibilityChanged();
    });
  }

  /** Which view currently hosts the chat, whether it is on screen and whether its UI has booted (for the API / tests). */
  get host(): { viewId: string; visible: boolean; ready: boolean } | undefined {
    return this.view ? { viewId: this.view.viewType, visible: this.view.visible, ready: this.booted.has(this.view.webview) } : undefined;
  }

  /** Shows the chat as an editor tab; reuses the open tab instead of stacking duplicates. */
  openInEditor(column: vscode.ViewColumn = vscode.ViewColumn.Beside): void {
    const existing = this.panels.values().next().value as vscode.WebviewPanel | undefined;
    if (existing) {
      existing.reveal(undefined, false);
      existing.webview.postMessage({ type: 'focusInput' } satisfies ToWebview).then(undefined, () => undefined);
      return;
    }
    const panel = vscode.window.createWebviewPanel(ChatViewProvider.panelViewType, 'LocalPilot Chat', column, {
      enableScripts: true,
      retainContextWhenHidden: true,
      localResourceRoots: this.resourceRoots(),
    });
    this.adoptPanel(panel);
  }

  /** Wires a chat editor tab — a new one, or one VS Code restored after a reload (so the chat stays where it was). */
  adoptPanel(panel: vscode.WebviewPanel): void {
    const title = this.controller.activeSession?.title;
    panel.title = title ? `LocalPilot · ${title}` : 'LocalPilot Chat';
    panel.iconPath = vscode.Uri.joinPath(this.ctx.extensionUri, 'media', 'icon.svg');
    this.panels.add(panel);
    this.wire(panel.webview, () => this.panels.delete(panel), panel);
    panel.onDidChangeViewState(() => this.controller.surfaceVisibilityChanged());
  }

  /** Location changes run one at a time; `reveal()` waits for a pending one so a focus never lands mid-move. */
  private locationOp: Promise<void> = Promise.resolve();

  /** Opens the chat wherever the user keeps it: the editor tab when `chat.location` is `editor`, otherwise the view (in whichever container VS Code has it). */
  reveal(): void {
    if (getChatLocation() === 'editor') {
      this.openInEditor(vscode.ViewColumn.Active);
      return;
    }
    // Always go through the focus command: it reveals the container wherever VS Code keeps the view, and never
    // targets a view handle that a native move has just disposed ("unknown webview view").
    void this.locationOp.then(() => this.focusView()).catch(() => undefined);
  }

  /**
   * Focuses the Chat view and makes sure it actually came up: right after a container change VS Code sometimes
   * accepts the focus, creates the pane and tears it down again a moment later, which would leave the user with an
   * empty part until they click the icon a second time. One verification pass covers that without ever fighting a
   * user who genuinely closed the part (a closed part hides the view; it does not dispose it).
   */
  private async focusView(): Promise<void> {
    const sleep = (ms: number) => new Promise<void>((r) => setTimeout(r, ms));
    for (let attempt = 0; attempt < 3; attempt++) {
      await vscode.commands.executeCommand(`${CHAT_VIEW_ID}.focus`).then(undefined, () => undefined);
      await sleep(400);
      if (this.view) {
        return;
      }
    }
  }

  /**
   * Moves the Chat view to the container for `loc` the way VS Code itself does (drag-and-drop, *Move View*), then
   * focuses it. Only the chat moves: the Agents view stays under the activity bar icon, so the icon never vanishes
   * and the primary side bar keeps a way back. Choosing the Primary Side Bar brings both views home.
   */
  applyLocation(loc: ChatLocation): Promise<void> {
    if (loc === 'editor') {
      this.openInEditor(vscode.ViewColumn.Active);
      return Promise.resolve();
    }
    this.locationOp = this.locationOp.then(() => this.moveTo(loc));
    return this.locationOp;
  }

  private async moveTo(loc: Exclude<ChatLocation, 'editor'>): Promise<void> {
    try {
      const viewIds = loc === 'sidebar' ? [CHAT_VIEW_ID, AGENTS_VIEW_ID] : [CHAT_VIEW_ID];
      await vscode.commands.executeCommand('vscode.moveViews', { viewIds, destinationId: CONTAINER_FOR[loc] });
      await vscode.commands.executeCommand(`${CHAT_VIEW_ID}.focus`);
      // The move disposed the view in the old container; only what happens to the new one matters from here.
      this.lastDisposal = undefined;
      void this.watchAfterMove().catch(() => undefined);
    } catch (e) {
      void vscode.window.showWarningMessage(`LocalPilot could not move the chat to the ${describeChatLocations().find((l) => l.id === loc)?.label ?? loc}: ${e instanceof Error ? e.message : String(e)}. Drag the Chat view there instead — VS Code remembers the position.`);
    }
  }

  /**
   * Right after a move the view is in transit (old pane disposed, new one created), and VS Code — reliably when
   * the target part was closed, e.g. the Panel — tears the freshly created pane down again a moment *after* it
   * resolved and was focused. Watch for a few seconds and focus again (bounded) when that happens, so the user is
   * not left with an empty part until they click the icon a second time. Only a pane that vanished almost at once,
   * before its UI had even booted, counts as such a teardown: a view that is hidden, or disposed after it was
   * visibly up, is the user closing the part and is left alone. Not awaited, so callers (and `reveal()`) are not
   * held up by the settle time.
   */
  private async watchAfterMove(): Promise<void> {
    const sleep = (ms: number) => new Promise<void>((r) => setTimeout(r, ms));
    let lastFocus = -1000;
    let settled = 0;
    let refocused = 0;
    for (let waited = 0; waited < 4000 && settled < 800; waited += 100) {
      if (this.view) {
        // Hidden, or up and booted: the move is over and whatever happens next is the user's doing.
        if (!this.view.visible || this.booted.has(this.view.webview)) {
          return;
        }
        settled += 100;
      } else {
        const d = this.lastDisposal;
        if (d && (d.booted || d.aliveMs > 1000)) {
          return;
        }
        settled = 0;
        if (waited - lastFocus >= 500) {
          if (refocused >= 4) {
            return;
          }
          lastFocus = waited;
          refocused++;
          await vscode.commands.executeCommand(`${CHAT_VIEW_ID}.focus`).then(undefined, () => undefined);
        }
      }
      await sleep(100);
    }
  }

  /** Quick pick that updates `localpilot.chat.location` and moves the chat right away. */
  async pickLocation(): Promise<void> {
    const current = getChatLocation();
    const pick = await vscode.window.showQuickPick(
      describeChatLocations().map((l) => ({ label: `$(${l.icon}) ${l.label}`, description: l.id === current ? 'current' : undefined, detail: l.detail, id: l.id })),
      { title: 'Move LocalPilot Chat To…', placeHolder: 'Where should the chat live? Dragging the view anywhere works too — VS Code remembers it.', matchOnDetail: true }
    );
    if (!pick) {
      return;
    }
    if (pick.id === current) {
      // Nothing to save; still focus, so re-picking brings back a view that was hidden or closed.
      await this.applyLocation(pick.id);
      return;
    }
    await vscode.workspace.getConfiguration('localpilot').update('chat.location', pick.id, vscode.ConfigurationTarget.Global);
    // The configuration listener performs the move; wait for it (moves are serialised) rather than starting a second one.
    await this.locationOp;
    if (getChatLocation() !== pick.id) {
      await this.applyLocation(pick.id);
    }
  }

  private wire(webview: vscode.Webview, onDispose: () => void, host: { onDidDispose: vscode.Event<void>; visible?: boolean }): void {
    webview.options = { enableScripts: true, localResourceRoots: this.resourceRoots() };
    webview.html = this.html(webview);
    // `postMessage` rejects once the webview is gone (a view torn down mid-stream, an editor tab closed while a
    // run is in flight); a rejection per streamed token would flood the extension host with unhandled errors.
    let disposed = false;
    const sink = {
      post: (m: ToWebview) => {
        if (!disposed) {
          webview.postMessage(m).then(undefined, () => undefined);
        }
      },
      visible: () => host.visible !== false,
    };
    const attach = this.controller.attach(sink);
    const sub = webview.onDidReceiveMessage((m: FromWebview) => {
      if (m.type === 'booted') {
        this.booted.add(webview);
        return;
      }
      if (m.type === 'ready') {
        // A re-parented or reloaded webview starts over on its boot screen; it alone gets the snapshot (and the
        // replay of any run in flight) — other hosts have been receiving the live stream all along.
        this.booted.delete(webview);
        void this.controller.sendInit(sink).catch((e) => sink.post({ type: 'toast', level: 'error', text: e instanceof Error ? e.message : String(e) }));
        return;
      }
      if (m.type === 'attachActive' || m.type === 'pickAttachment') {
        return void this.handleAttachment(m, sink);
      }
      void this.controller.handle(m, sink).catch((e) => sink.post({ type: 'toast', level: 'error', text: e instanceof Error ? e.message : String(e) }));
    });
    host.onDidDispose(() => {
      disposed = true;
      attach.dispose();
      sub.dispose();
      onDispose();
    });
  }

  private async handleAttachment(m: FromWebview, sink: { post: (m: ToWebview) => void }): Promise<void> {
    if (m.type === 'attachActive') {
      const ed = currentEditor();
      if (!ed) {
        return sink.post({ type: 'toast', level: 'error', text: 'No active editor' });
      }
      const rel = vscode.workspace.asRelativePath(ed.document.uri);
      const ref = ed.selection.isEmpty ? rel : `${rel}#L${ed.selection.start.line + 1}-L${ed.selection.end.line + 1}`;
      return void sink.post({ type: 'toast', level: 'info', text: `attach:${ref}` });
    }
    if (m.type === 'pickAttachment') {
      const picked = await vscode.window.showOpenDialog({ canSelectMany: true, openLabel: 'Attach', defaultUri: vscode.workspace.workspaceFolders?.[0]?.uri, filters: ATTACH_FILTERS });
      for (const uri of picked ?? []) {
        // Images go to the vision attachment row; everything else (code, PDF, DOCX, notebooks, …) becomes a file chip.
        if (attachmentKind(uri.fsPath) === 'image') {
          await this.controller.handle({ type: 'attachUri', uri: uri.toString() }, sink);
        } else {
          sink.post({ type: 'toast', level: 'info', text: `attach:${vscode.workspace.asRelativePath(uri)}` });
        }
      }
    }
  }

  /** `media/` for the chat's own files; `dist/webview/` for Mermaid, loaded only when an answer has a diagram. */
  private resourceRoots(): vscode.Uri[] {
    return [vscode.Uri.joinPath(this.ctx.extensionUri, 'media'), vscode.Uri.joinPath(this.ctx.extensionUri, 'dist', 'webview')];
  }

  private html(webview: vscode.Webview): string {
    const media = (f: string) => webview.asWebviewUri(vscode.Uri.joinPath(this.ctx.extensionUri, 'media', f));
    const mermaidSrc = webview.asWebviewUri(vscode.Uri.joinPath(this.ctx.extensionUri, 'dist', 'webview', 'mermaid.js'));
    const nonce = Array.from({ length: 24 }, () => 'abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789'[Math.floor(Math.random() * 62)]).join('');
    const svg = (d: string) => `<svg viewBox="0 0 16 16" aria-hidden="true">${d}</svg>`;
    // localpilot.appearance.*: the first paint already has the user's density, text size and motion (no restyle flash);
    // later changes arrive as the 'appearance' message. getConfig() only returns the enum values, so they are safe here.
    const look = appearanceMsg();
    return /* html */ `<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="UTF-8" />
<meta name="viewport" content="width=device-width, initial-scale=1.0" />
<meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src ${webview.cspSource} 'unsafe-inline'; script-src 'nonce-${nonce}'; img-src ${webview.cspSource} data:; font-src ${webview.cspSource};" />
<link rel="stylesheet" href="${media('chat.css')}" />
<link rel="stylesheet" href="${media('continuity.css')}" />
<link rel="stylesheet" href="${media('agents.css')}" />
<title>LocalPilot</title>
</head>
<body data-mermaid="${mermaidSrc}" data-density="${look.density}" data-text-size="${look.textSize}" data-motion="${look.motion}">
<div id="app">
  <div id="boot" class="boot" role="status" aria-label="Loading LocalPilot"><div class="boot-logo"><svg viewBox="0 0 24 24" aria-hidden="true"><path d="M4 5.5A2.5 2.5 0 0 1 6.5 3h11A2.5 2.5 0 0 1 20 5.5v8a2.5 2.5 0 0 1-2.5 2.5H13l-4.5 4v-4h-2A2.5 2.5 0 0 1 4 13.5z"/><circle cx="9" cy="9.5" r="1.1" fill="currentColor" stroke="none"/><circle cx="15" cy="9.5" r="1.1" fill="currentColor" stroke="none"/><path d="M12 3V1.5"/><circle cx="12" cy="1.2" r=".8" fill="currentColor" stroke="none"/></svg></div><span class="boot-dots"><i></i><i></i><i></i></span></div>
  <div id="progress" class="progress hidden" aria-hidden="true"></div>
  <header id="tabbar" class="tabbar">
    <nav id="tabs" class="tabs" role="tablist" aria-label="Chats"></nav>
    <button id="btnNewTab" class="ib" title="New chat — runs in parallel" aria-label="New chat">${svg('<path d="M8 3v10M3 8h10"/>')}</button>
    <button id="btnHistory" class="ib badge" data-n="0" aria-label="All chats" title="All chats">${svg('<path d="M2.5 8a5.5 5.5 0 1 0 1.6-3.9M2.5 2.5v2.2h2.2M8 5v3l2 1.5"/>')}</button>
  </header>
  <div id="bgruns" class="bgruns hidden" role="region" aria-label="Agents"></div>
  <div id="offline" class="offline hidden" role="status" aria-live="polite"></div>
  <main id="messages" role="log" aria-live="off" aria-label="Conversation"></main>
  <footer id="composer">
    <div id="approvals" aria-live="assertive"></div>
    <div id="tasks" class="panel hidden">
      <button id="tasksToggle" class="panel-head" aria-expanded="true" aria-controls="tasksList"><span class="chev">${svg('<path d="M6 4l4 4-4 4"/>')}</span><span id="tasksLabel">Tasks</span><span class="spacer"></span><span id="tasksMeter" class="meter"><i></i></span></button>
      <ul id="tasksList" class="panel-body"></ul>
    </div>
    <div id="changes" class="panel hidden">
      <div class="panel-head">
        <button id="changesToggle" class="panel-toggle" aria-expanded="false" aria-controls="changesList"><span class="chev">${svg('<path d="M6 4l4 4-4 4"/>')}</span><span id="changesLabel">0 files changed</span></button><span id="changesMeter" class="meter hidden" role="progressbar" aria-label="Files reviewed" aria-valuemin="0" aria-valuemax="0" aria-valuenow="0"><i></i></span><span class="spacer"></span><button class="btn ghost" data-a="reviewAll" title="Open every change of this chat in one multi-file diff" aria-label="Open all changes in one diff">${svg('<path d="M6 4.5v-2h5.5l2 2V11h-2"/><path d="M2.5 4.5h6l2 2v7h-8z"/><path d="M4.5 9.5h4M4.5 11.5h2.5"/>')}</button><button class="btn ghost" data-a="undoAll" title="Reject all changes">${svg('<path d="M3 7h7a3 3 0 0 1 0 6H8M3 7l3-3M3 7l3 3"/>')}<span class="long">Reject all</span></button><button class="btn ghost" data-a="keepAll" title="Accept all changes">${svg('<path d="M3 8.5l3 3 7-7"/>')}<span class="long">Accept all</span></button><button class="btn primary" data-a="review" title="Review file by file: opens the first file not reviewed yet in a side-by-side diff">${svg('<path d="M4 2.5h5l3 3v8H4z"/><path d="M9 2.5v3h3M8 6.5v3M6.5 8h3M6.5 11.5h3"/>')}<span class="long">Review</span></button>
      </div>
      <ul id="changesList" class="panel-body hidden" aria-label="Changed files: j and k move, a accepts, r rejects, Enter opens the diff"></ul>
    </div>
    <div id="status" class="status hidden" role="status" aria-live="polite"><span class="spinner"></span><span id="statusText" class="text"></span></div>
    <div id="autoApprove" class="autoapprove hidden">
      <button id="aaToggle" class="aa-head" aria-expanded="false" title="What the agent may do without asking"><span class="chev">${svg('<path d="M6 4l4 4-4 4"/>')}</span><span class="aa-k">Auto-approve:</span><span id="aaLabel" class="aa-v">none</span></button>
      <div id="aaBody" class="aa-body hidden" role="group" aria-label="Auto-approve"></div>
    </div>
    <div id="box" class="box">
      <div class="ctx-row">
        <button id="folderBtn" class="ctxbtn folder hidden" aria-haspopup="listbox" title="The folder this chat works in">${svg('<path d="M2 4.5A1.5 1.5 0 0 1 3.5 3h3l1.5 1.5h4.5A1.5 1.5 0 0 1 14 6v5.5a1.5 1.5 0 0 1-1.5 1.5h-9A1.5 1.5 0 0 1 2 11.5z"/>')}<span class="lbl"></span><span class="chev">${svg('<path d="M4 6l4 4 4-4"/>')}</span></button>
        <button id="btnAddCtx" class="ctxbtn" title="Add context (@)"><span class="at">@</span><span class="lbl">Add context</span></button>
        <div id="chips" class="chips"></div>
      </div>
      <textarea id="input" rows="1" placeholder="Ask anything, or describe a task…" aria-label="Chat input"></textarea>
      <div id="hints" class="hints hidden" role="group" aria-label="Message box shortcuts"><button type="button" data-h="@" title="Add a file, folder or other context"><b>@</b> file</button><span aria-hidden="true">·</span><button type="button" data-h="#" title="Attach #codebase: the project structure, import graph and files related to your message"><b>#</b> codebase</button><span aria-hidden="true">·</span><button type="button" data-h="/" title="Commands, modes and skills"><b>/</b> command</button></div>
      <div id="runHint" class="hints runhint hidden" role="group" aria-label="Sending while the agent runs"></div>
      <div class="row">
        <button id="modeBtn" class="pick mode" title="Mode"><span id="modeIcon" class="ico"></span><span id="modeLabel" class="lbl">Agent</span><span class="chev">${svg('<path d="M4 6l4 4 4-4"/>')}</span></button>
        <button id="modelBtn" class="pick model" title="Model"><span class="ico">${svg('<rect x="4" y="4" width="8" height="8" rx="1.5"/><path d="M6.5 6.5h3v3h-3zM6 1.5V4M10 1.5V4M6 12v2.5M10 12v2.5M1.5 6H4M1.5 10H4M12 6h2.5M12 10h2.5"/>')}</span><span id="modelLabel" class="lbl">Auto</span><span class="chev">${svg('<path d="M4 6l4 4 4-4"/>')}</span></button>
        <button id="thinkBtn" class="pick think hidden" title="How hard the model thinks in this chat"><span class="ico">${svg('<path d="M8 2.5a4 4 0 0 0-2.5 7.1V11h5V9.6A4 4 0 0 0 8 2.5zM6 13h4"/>')}</span><span id="thinkLabel" class="lbl">Think</span><span class="chev">${svg('<path d="M4 6l4 4 4-4"/>')}</span></button>
        <button id="skillsBtn" class="pick skills" title="Skills for this chat"><span class="ico">${svg('<path d="M3 3h4a2 2 0 0 1 2 2v9a1.5 1.5 0 0 0-1.5-1.5H3zM13 3H9a2 2 0 0 0-2 2v9a1.5 1.5 0 0 1 1.5-1.5H13z"/>')}</span><span id="skillsLabel" class="lbl">Skills</span><span class="chev">${svg('<path d="M4 6l4 4 4-4"/>')}</span></button>
        <span class="spacer"></span>
        <button id="btnComposerMore" class="ib" aria-label="More composer actions: prompt library" title="Prompt library and more" aria-haspopup="listbox">${svg('<path d="M3.5 8h.01M8 8h.01M12.5 8h.01" stroke-width="2.4"/>')}</button>
        <button id="btnImprove" class="ib" title="Improve prompt — rewrite the draft into a precise request using the open file and project. Nothing is sent." aria-label="Improve prompt">${svg('<path d="M8 2.5l1.2 2.8L12 6.5 9.2 7.7 8 10.5 6.8 7.7 4 6.5l2.8-1.2zM12.5 10l.6 1.4 1.4.6-1.4.6-.6 1.4-.6-1.4-1.4-.6 1.4-.6z"/>')}</button>
        <button id="btnImage" class="ib" aria-label="Attach image or screenshot" title="Attach image or take a screenshot (area, window, screen)">${svg('<rect x="2.5" y="3.5" width="11" height="9" rx="1.5"/><circle cx="6" cy="7" r="1.2"/><path d="M13.5 10.5l-3-3-4 4-1.5-1.5-2.5 2.5"/>')}</button>
        <span id="usagePill" class="usage hidden"><span class="tok"></span><span class="cost"></span></span>
        <button id="ctxMeter" class="ctx" title="Context usage"><span class="ring"></span><span class="txt">0%</span></button>
        <button id="btnSend" class="send" aria-label="Send" title="Send (Enter)">${svg('<path d="M8 13V3M3.5 7.5L8 3l4.5 4.5"/>')}</button>
        <button id="btnPause" class="send pause hidden" title="Pause after the current step" aria-label="Pause after the current step">${svg('<path d="M5.5 3.5v9M10.5 3.5v9" stroke-width="2.2"/>')}</button>
        <button id="btnStop" class="send stop hidden" aria-label="Stop" title="Stop (Esc)">${svg('<rect x="4" y="4" width="8" height="8" rx="1.5" fill="currentColor"/>')}</button>
      </div>
    </div>
    <p id="disclaimer" class="disclaimer hidden">AI can make mistakes. Review generated changes before applying.</p>
  </footer>
  <div id="popover" class="popover hidden"></div>
  <div id="trace" class="sheet hidden" role="dialog" aria-modal="true" aria-label="Run trace"></div><div id="promptLib" class="sheet hidden" role="dialog" aria-modal="true" aria-label="Prompt library"></div>
  <div id="toasts" role="status" aria-live="polite"><div id="toastAlerts" role="alert"></div></div>
</div>
<script nonce="${nonce}" src="${media('chat.js')}"></script>
<script nonce="${nonce}" src="${media('continuity.js')}"></script>
</body>
</html>`;
  }
}
