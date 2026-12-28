using System.Net;
using System.Text;
using FurtherAgent.Core;
using Markdig;
using Markdig.Renderers;
using Markdig.Renderers.Html;
using Markdig.Renderers.Html.Inlines;
using Markdig.Syntax.Inlines;

namespace FurtherAgent.Mobile;

public static class Transcript
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().UsePipeTables().DisableHtml().Build();
    private static string E(string text) => WebUtility.HtmlEncode(text);
    private sealed class SafeLink(SessionView view, ICollection<RemoteFile>? inlineImages, ISet<string> clickPreviews) : HtmlObjectRenderer<LinkInline>
    {
        protected override void Write(HtmlRenderer renderer, LinkInline link)
        {
            var file = RemoteFileReferences.Resolve(view.OutputFiles, link.Url ?? "");
            if (file is not null)
            {
                bool clickOnly = ChatFilePreview.RequiresClick(file) || !link.IsImage && ChatFilePreview.IsSupported(file.Name);
                if (clickOnly) clickPreviews.Add(file.Id);
                else if (ImageThumbnail.Supported(file.Name)) inlineImages?.Add(file);
                renderer.Write(AttachmentHtml(file, clickOnly, clickOnly ? LinkLabel(link) : null));
                return;
            }
            bool allowed = Uri.TryCreate(link.Url, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" or "attachment";
            if (allowed) { renderer.Write("<a href=\""); renderer.WriteEscapeUrl(link.Url); renderer.Write("\">"); }
            renderer.WriteChildren(link);
            if (allowed) renderer.Write("</a>");
        }
    }
    private sealed class SafeAutoLink : HtmlObjectRenderer<AutolinkInline>
    {
        protected override void Write(HtmlRenderer renderer, AutolinkInline link)
        {
            bool allowed = Uri.TryCreate(link.Url, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http";
            if (allowed) { renderer.Write("<a href=\""); renderer.WriteEscapeUrl(link.Url); renderer.Write("\">"); }
            renderer.WriteEscape(link.Url);
            if (allowed) renderer.Write("</a>");
        }
    }
    private static string MarkdownHtml(string text, SessionView view, ICollection<RemoteFile>? inlineImages, ISet<string> clickPreviews)
    {
        using var writer = new StringWriter();
        var renderer = new HtmlRenderer(writer); Pipeline.Setup(renderer);
        renderer.ObjectRenderers.RemoveAll(r => r is LinkInlineRenderer or AutolinkInlineRenderer);
        renderer.ObjectRenderers.Add(new SafeLink(view, inlineImages, clickPreviews)); renderer.ObjectRenderers.Add(new SafeAutoLink());
        renderer.Render(Markdown.Parse(text, Pipeline));
        return writer.ToString();
    }
    private static string LinkLabel(ContainerInline link)
    {
        var label = new StringBuilder();
        for (var child = link.FirstChild; child is not null; child = child.NextSibling)
            switch (child)
            {
                case LiteralInline literal: label.Append(literal.Content); break;
                case CodeInline code: label.Append(code.Content); break;
                case LineBreakInline: label.Append(' '); break;
                case ContainerInline nested: label.Append(LinkLabel(nested)); break;
            }
        return label.ToString().Trim();
    }
    private static string AttachmentHtml(RemoteFile file, bool clickOnly = false, string? title = null)
    {
        string link = "attachment:" + Uri.EscapeDataString(file.Id), label = E(string.IsNullOrWhiteSpace(title) ? file.Name : title);
        if (clickOnly || ChatFilePreview.RequiresClick(file))
        {
            string action = ChatFilePreview.IsHtml(file.Name) ? "查看网页" : ChatFilePreview.IsGif(file.Name) ? "查看动图" : "查看图片";
            return $"<a class='attachment-preview' href='fa-preview:{Uri.EscapeDataString(file.Id)}'>{label} · {action}</a>";
        }
        return ImageThumbnail.Supported(file.Name)
            ? $"<a class='attachment-image' href='{E(link)}'><img data-attachment='{E(file.Id)}' data-version='{E(file.Version)}' alt='{label}' width='320' height='240'><span>{label} · 点击打开原图</span></a>"
            : $"<a href='{E(link)}'>{label}</a>";
    }
    public static string FileSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024d:N1} KiB",
        _ => $"{bytes / 1048576d:N1} MiB"
    };

    public static string Render(SessionView view, bool hasOlder = false, bool readingOlder = false, int conversationLimit = 32,
        ICollection<RemoteFile>? inlineImages = null)
    {
        var html = new StringBuilder();
        var renderedImages = new List<RemoteFile>();
        var clickPreviews = new HashSet<string>(StringComparer.Ordinal);
        if (hasOlder) html.Append("<p class='history'><a id='older' href='fa-history://older'>加载更早的记录</a></p>");
        else if (view.Messages.Count > 0) html.Append("<p class='history'>已到已加载历史的开头</p>");
        int renderCount = OperationGroups.TakeConversations(view.Messages, conversationLimit).Count;
        bool operationGroup = false;
        for (int i = 0; i < renderCount; i++)
        {
            var entry = ChatPresentation.Display(view.Messages[i]);
            if (entry.Operations is { } operations)
            {
                if (operationGroup) { html.Append("</details></section>"); operationGroup = false; }
                html.Append($"<section id='m-{(view.History?.Start ?? 0) + i}'><details class='operations' id='ops-{(view.History?.Start ?? 0) + i}'><summary>{E(entry.Text)}</summary>");
                for (int j = 0; j < operations.Count; j++)
                {
                    var op = OperationSummary.Display(operations[j]);
                    html.Append($"<p class='operation'>{E(op.Text)}</p>");
                }
                html.Append("</details></section>"); continue;
            }
            string kind = ChatPresentation.Kind(entry);
            string text = entry.Text.Length <= 8000 ? entry.Text : entry.Text[..8000] + "\n[长内容显示已截断，可复制原文或在电脑查看]";
            // Large tool output and compaction summaries are plain text, not Markdown trees.
            string content;
            try { content = kind is "tool" or "reasoning" or "system" || entry.Text.Length > 8000 ? "<pre class='plain'>" + E(text) + "</pre>" : MarkdownHtml(text, view, renderedImages, clickPreviews); }
            catch (Exception) { content = "<pre class='plain'>" + E(text) + "</pre>"; }
            bool operation = kind is "tool" or "reasoning" or "system";
            if (operation && !operationGroup)
            {
                int count = 0;
                while (i + count < renderCount && !HistoryPaging.IsConversation(view.Messages[i + count])) count++;
                // A snapshot does not prove individual tools succeeded. Never invent a completion status.
                html.Append($"<section id='m-{(view.History?.Start ?? 0) + i}'><details class='operations' id='ops-{(view.History?.Start ?? 0) + i}'><summary>{count} 项操作记录</summary>");
                operationGroup = true;
            }
            if (!operation && operationGroup) { html.Append("</details></section>"); operationGroup = false; }
            if (operation)
                html.Append($"<p class='operation'>{E(OperationSummary.Display(entry).Text)}</p>");
            else
                html.Append($"<section id='m-{(view.History?.Start ?? 0) + i}'><article class='{kind}'><div class='body'>{content}</div><a class='copy' aria-label='复制消息' href='fa-copy://{i}'></a></article></section>");
        }
        if (operationGroup) html.Append("</details></section>");
        if (readingOlder) html.Append("<p class='history'><a href='fa-history://latest'>回到最新记录</a></p>");
        var galleryFiles = view.OutputFiles?.Where(f => f.Id.StartsWith("outbox/", StringComparison.Ordinal)).ToArray() ?? [];
        if (galleryFiles.Length > 0)
        {
            // Avoid copying and scanning the entire transcript for every picture.
            var displayed = renderedImages.Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var picture in galleryFiles.Where(f => ImageThumbnail.Supported(f.Name) && !ChatFilePreview.RequiresClick(f) && !clickPreviews.Contains(f.Id)))
                if (displayed.Add(picture.Id))
                {
                    html.Append(AttachmentHtml(picture));
                    renderedImages.Add(picture);
                }
            html.Append($"<aside class='files'><details id='session-files'><summary>会话文件 · {galleryFiles.Length} 个</summary><div class='file-list'>");
            foreach (var file in galleryFiles)
                if (ChatFilePreview.RequiresClick(file) || clickPreviews.Contains(file.Id))
                    html.Append("<p>" + AttachmentHtml(file, true) + "</p>");
                else
                    html.Append($"<p><a href='attachment:{Uri.EscapeDataString(file.Name)}'>{E(file.Name)} · {FileSize(file.Size)} · 下载</a></p>");
            html.Append("</div></details></aside>");
        }
        if (view.Messages.Count == 0) html.Append("<div class='empty'><b>从这里继续工作</b><p>发送一条消息，远端 Agent 会在原会话中回复。</p></div>");
        if (inlineImages is not null)
            foreach (var file in renderedImages.DistinctBy(f => f.Id)) inlineImages.Add(file);
        return html.ToString();
    }

    // Remote HTML/scripts/images cannot execute or load. Links are intercepted by the native page.
    public const string Shell = """
<!doctype html><html lang="zh"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'; script-src 'unsafe-inline'; img-src data:; base-uri 'none'; form-action 'none'">
<style>
:root{color-scheme:light dark;--bg:#fff;--card:#fff;--operations:#f5f6f7;--text:#202428;--muted:#56685d;--line:#e0e7df;--user:#e4efe7}*{box-sizing:border-box}body{margin:0;padding:12px 18px 20px;background:var(--bg);color:var(--text);font:16px/1.65 system-ui,sans-serif;overflow-wrap:anywhere}article{margin:0 0 20px}.user{background:var(--user);border-radius:20px;padding:12px 15px;margin-left:28px}.assistant{padding:0;margin:0 0 24px}.copy{width:44px;justify-content:center;vertical-align:middle;font:20px/1 system-ui;text-decoration:none}
.copy::before{content:"";width:12px;height:14px;border:1.6px solid currentColor;border-radius:3px;box-shadow:-4px -4px 0 -2px var(--card),-4px -4px currentColor}
.user .copy::before{box-shadow:-4px -4px 0 -2px var(--user),-4px -4px currentColor}
.body{display:contents}
.body>p:last-child{display:inline}
.body>p:only-child{margin:0}
#jump{position:fixed;bottom:10px;left:50%;transform:translateX(-50%);width:44px;height:44px;border-radius:50%;border:1px solid var(--line);color:var(--text);background:var(--card);font-size:22px;box-shadow:0 2px 8px #0002}
p{margin:8px 0}p:first-child{margin-top:0}p:last-child{margin-bottom:0}h1,h2,h3,h4,h5,h6{font-size:17px;line-height:1.45;margin:14px 0 6px}h1{font-size:18px}.body>:first-child{margin-top:0}ul,ol{margin-block:8px}li+li{margin-top:3px}pre{overflow-x:auto;background:var(--bg);padding:12px;border-radius:9px;font:14px/1.55 monospace;white-space:pre}code{font:14px monospace;background:var(--bg)}table{display:block;overflow-x:auto;border-collapse:collapse;font-size:14px}td,th{border:1px solid var(--line);padding:7px 10px;min-width:70px}blockquote{margin:10px 0;border-left:3px solid #81ad93;padding-left:12px;color:var(--muted)}a{color:#428062}img{max-width:100%}details{margin:10px 0;font-size:13px;color:var(--muted)}.operations{background:var(--operations);border-radius:12px;padding:12px 14px}.operation{border-top:1px solid var(--line);padding:8px 0}summary{min-height:24px;line-height:24px}summary{cursor:pointer}.empty{text-align:center;padding:64px 20px;color:var(--muted)}.empty b{color:var(--text);font-size:20px}ul,ol{padding-left:22px}
.attachment-image{display:block;margin:12px 0;max-width:320px}.attachment-image img{display:block;object-fit:contain;border-radius:10px;background:var(--operations)}.attachment-image span{display:block;font-size:12px;color:var(--muted)}
.attachment-preview{display:inline-flex;align-items:center;min-height:44px;margin:4px 0;padding:6px 12px;border:1px solid var(--line);border-radius:10px;text-decoration:none}
.file-list{max-height:240px;overflow:auto}.files>details>summary{white-space:nowrap;overflow:hidden;text-overflow:ellipsis}
.files>details>summary{line-height:44px}.file-list p{margin:0}.file-list a{display:flex;align-items:center;min-height:44px;overflow-wrap:anywhere}
.history{text-align:center;font-size:12px;color:var(--muted)}pre.plain{white-space:pre-wrap;word-break:break-word}
:root{--link:#30694f;--code:#f2f5f3}
#chat{max-width:720px;margin-inline:auto}
body{padding-inline:clamp(12px,4vw,24px)}
a{color:var(--link)}
pre,code{background:var(--code)}pre code{font:inherit}pre.plain{font:inherit;background:transparent;padding:0}
.user{margin-left:clamp(12px,7vw,36px)}
.copy,.history a{display:inline-flex;align-items:center;min-height:44px;padding-block:0}
.history a{padding-inline:14px}
a:active{opacity:.65}
a:focus-visible,summary:focus-visible{outline:2px solid var(--link);outline-offset:2px}
:root[data-theme=dark]{color-scheme:dark;--bg:#101c17;--card:#182820;--operations:#182820;--text:#e4ece6;--muted:#a1b4a7;--line:#2b4034;--user:#264637;--link:#9fd6b5;--code:#1b2e24}
:root[data-theme=light]{color-scheme:light}
@media(prefers-color-scheme:dark){:root:not([data-theme]){--bg:#101c17;--card:#182820;--operations:#182820;--text:#e4ece6;--muted:#a1b4a7;--line:#2b4034;--user:#264637;--link:#9fd6b5;--code:#1b2e24}}
</style></head><body><main id="chat"></main>
<button id="jump" hidden aria-label="回到最新消息">↓</button>
<script>
const jump=document.getElementById('jump');
function updateJump(){jump.hidden=document.documentElement.scrollHeight-innerHeight-scrollY<=100;}
jump.onclick=()=>{
 armed=false;
 const latest=document.querySelector('.history a[href="fa-history://latest"]');
 if(latest)latest.click();else scrollTo(0,document.documentElement.scrollHeight);
};
addEventListener('scroll',updateJump,{passive:true});
addEventListener('resize',updateJump);
if(window.ResizeObserver)new ResizeObserver(updateJump).observe(document.getElementById('chat'));
let armed=false,loading=false,touchY=null;
let attachmentImages=new Map();
// Lite keeps one WebView. Detach inactive trees so their links, images and
// expanded details are preserved without participating in layout or queries.
const workspaces=new Map();
let workspaceKey='';
function activateWorkspace(key,open){
 const keep=new Set(open),chat=document.getElementById('chat');
 for(const old of workspaces.keys())if(!keep.has(old))workspaces.delete(old);
 if(workspaceKey===key)return true;
 ++renderVersion;
 if(workspaceKey&&keep.has(workspaceKey)){
  const content=document.createDocumentFragment(),y=scrollY,bottom=innerHeight+y>=document.body.scrollHeight-100;
  while(chat.firstChild)content.appendChild(chat.firstChild);
  workspaces.set(workspaceKey,{content,y,bottom,images:attachmentImages});
 }else chat.textContent='';
 workspaceKey=key;
 const saved=workspaces.get(key);
 workspaces.delete(key);
 attachmentImages=saved?.images||new Map();
 armed=loading=false;touchY=null;
 if(saved)chat.appendChild(saved.content);
 scrollTo(0,saved?.bottom?document.body.scrollHeight:saved?.y||0);
 updateJump();
 return !!saved;
}
function setAttachmentImage(id,version,data){
 const key=id?JSON.stringify([id,version]):null, visible=key?null:new Set();
 for(const image of document.querySelectorAll('img[data-attachment]')){
  const item=JSON.stringify([image.dataset.attachment,image.dataset.version]);
  if(key&&key!==item)continue;
  if(key)attachmentImages.set(key,data);else visible.add(item);
  const source=attachmentImages.get(item);
  if(source&&image.getAttribute('src')!==source)image.src=source;
 }
 if(visible)for(const old of attachmentImages.keys())if(!visible.has(old))attachmentImages.delete(old);
}
function older(){if(!loading&&document.getElementById('older')){loading=true;location.href='fa-history://older';}}
function headingTowardHistory(towardOlder){armed=towardOlder;if(armed&&scrollY<30)older();}
addEventListener('touchstart',e=>{touchY=e.touches.length===1?e.touches[0].clientY:null;},{passive:true});
addEventListener('touchmove',e=>{
 const next=e.touches.length===1?e.touches[0].clientY:null;
 if(next!==null&&touchY!==null&&next!==touchY)headingTowardHistory(next>touchY);
 touchY=next;
},{passive:true});
addEventListener('wheel',e=>{if(e.deltaY!==0)headingTowardHistory(e.deltaY<0);},{passive:true});
addEventListener('scroll',()=>{if(armed&&scrollY<30){armed=false;older();}},{passive:true});
addEventListener('click',e=>{if(e.target.closest('#older')){e.preventDefault();older();}});
function historyLoadDone(){loading=false;}
// Reconcile keyed messages and their children in place, preserving selection and nested scroll positions.
function patchNode(current,next){
 if(current.nodeType!==next.nodeType||current.nodeName!==next.nodeName){const replacement=next.cloneNode(true);current.replaceWith(replacement);return replacement;}
 if(current.nodeType===Node.TEXT_NODE){if(current.nodeValue!==next.nodeValue)current.nodeValue=next.nodeValue;return current;}
 if(current.nodeType!==Node.ELEMENT_NODE)return current;
 const sameImage=current.tagName==='IMG'&&current.dataset.attachment&&current.dataset.attachment===next.dataset.attachment&&current.dataset.version===next.dataset.version;
 for(const attr of [...current.attributes])if(!(current.tagName==='DETAILS'&&attr.name==='open')&&!(sameImage&&attr.name==='src')&&!next.hasAttribute(attr.name))current.removeAttribute(attr.name);
 for(const attr of next.attributes)if(!(current.tagName==='DETAILS'&&attr.name==='open')&&current.getAttribute(attr.name)!==attr.value)current.setAttribute(attr.name,attr.value);
 patchChildren(current,next);return current;
}
function patchChildren(current,next){
 const keyed=new Map([...current.children].filter(n=>n.id).map(n=>[n.id,n]));
 let cursor=current.firstChild;
 for(const desired of [...next.childNodes]){
  let node=desired.nodeType===Node.ELEMENT_NODE&&desired.id?keyed.get(desired.id):cursor;
  if(node&&node.nodeType===Node.ELEMENT_NODE&&node.id!==((desired.nodeType===Node.ELEMENT_NODE&&desired.id)||''))node=null;
  if(!node){node=desired.cloneNode(true);current.insertBefore(node,cursor);}
  else{if(node!==cursor)current.insertBefore(node,cursor);node=patchNode(node,desired);}
  cursor=node.nextSibling;
 }
 while(cursor){const nextNode=cursor.nextSibling;cursor.remove();cursor=nextNode;}
}
let renderVersion=0;
function renderTranscript(html,reset,prepend){
 const chat=document.getElementById('chat');
 const bottom=innerHeight+scrollY>=document.body.scrollHeight-100,y=scrollY;
 const anchor=[...chat.querySelectorAll('section')].find(x=>x.getBoundingClientRect().bottom>0);
 const aid=anchor?.id,ay=anchor?.getBoundingClientRect().top;
 const template=document.createElement('template');template.innerHTML=html;
 if(reset){attachmentImages.clear();chat.textContent='';chat.appendChild(template.content);}else patchChildren(chat,template.content);
 setAttachmentImage('', '', '');
 armed=false;if(reset)loading=false;const version=++renderVersion;
 requestAnimationFrame(()=>{
  if(version!==renderVersion)return;
  const a=aid&&document.getElementById(aid);
  if(!reset&&(prepend||!bottom)&&a)scrollTo(0,scrollY+a.getBoundingClientRect().top-ay);
  else scrollTo(0,reset||bottom?document.body.scrollHeight:y);
  updateJump();
 });
}
</script></body></html>
""";

    public static SessionView Preview => new("preview", "随时接回你的工作", "", "idle", null,
    [new("user", "帮我梳理一下 Android 首版的重点。"),
     new("assistant", "## 工作继续，地点随你\n\n在手机上查看远端会话、继续对话，及时处理需要你确认的事项。\n\n- **会话同步**：接回电脑上的原会话\n- **文件交付**：上传资料，下载任务产物\n- **可靠连接**：断线恢复读取，不重复发送\n\n这是**离线界面预览**，不会连接设备或执行任务。"),
     new("工具", "已整理首版功能。", "此处展示工具过程。真实连接后会显示远端返回的详情。"),
     new("assistant", "你可以先打开右上角的 **连接**，填写远端授权码。\n\n```text\nAndroid → 中继 ← 电脑 / 服务器 → Agent\n```\n\n配置保存在手机，远端任务仍在原设备执行。")], [], CanSend: false, CanStop: false);
}
