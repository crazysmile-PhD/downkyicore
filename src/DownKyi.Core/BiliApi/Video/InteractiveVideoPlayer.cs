using System.Globalization;
using System.Text.Json;

namespace DownKyi.Core.BiliApi.Video;

public sealed class InteractiveVideoPlayer
{
    private const string StoryDeclaration = "const story =";
    private readonly InteractiveVideoGraph _graph;
    private readonly Dictionary<string, object> _nodes = new(StringComparer.Ordinal);

    public static string CreateHtml(InteractiveVideoGraph graph, IReadOnlyDictionary<long, string> mediaPaths,
        bool is360 = false, InteractivePlayerAssets? assets = null) =>
        new InteractiveVideoPlayer(graph, mediaPaths).CreateHtml(is360, assets);

    public InteractiveVideoPlayer(InteractiveVideoGraph graph, IReadOnlyDictionary<long, string> mediaPaths)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(mediaPaths);
        if (!graph.Nodes.TryGetValue(graph.StartEdgeId, out var root))
            throw new ArgumentException("The graph does not contain its initial node.", nameof(graph));

        var variableTypes = GetVariableTypes(root);

        _graph = graph;
        foreach (var node in graph.Nodes.Values)
        {
            if (!ReferenceEquals(node, root)) ValidateVariables(node, variableTypes);
            if (!mediaPaths.TryGetValue(node.Cid, out var path))
                throw new ArgumentException("A graph node is missing its media file.", nameof(mediaPaths));
            if (node.Questions.Count > 1) throw Unsupported();
            var question = node.Questions.SingleOrDefault();
            if (question != null) ValidateQuestion(question);
            var choices = question?.Choices.Select(choice =>
            {
                if (!graph.Nodes.TryGetValue(choice.EdgeId, out var target) || target.Cid != choice.Cid)
                    throw new ArgumentException("A graph choice is missing its target node.", nameof(graph));
                return new
                {
                    text = choice.Text,
                    target = choice.EdgeId.ToString(CultureInfo.InvariantCulture),
                    x = question.Type == 2 ? choice.X / question.Width * 100 : null,
                    y = question.Type == 2 ? choice.Y / question.Height * 100 : null,
                    condition = InteractiveExpression.ParseCondition(choice.Condition, variableTypes),
                    actions = InteractiveExpression.ParseActions(choice.NativeAction, variableTypes),
                    isDefault = choice.IsDefault
                };
            }).ToArray() ?? [];
            if (node.IsLeaf == (choices.Length > 0))
                throw new ArgumentException("The graph has an invalid terminal node.", nameof(graph));
            _nodes.Add(node.EdgeId.ToString(CultureInfo.InvariantCulture), new
            {
                title = node.Title,
                media = EncodeRelativePath(path),
                cid = node.Cid.ToString(CultureInfo.InvariantCulture),
                type = question?.Type ?? -1,
                duration = question?.Duration ?? -1,
                pause = question?.PauseVideo == 1,
                startTimeR = question?.StartTimeR ?? 0,
                choices
            });
        }
    }

    public string CreateHtml(bool is360, InteractivePlayerAssets? assets)
    {
        var graph = _graph;
        var variables = graph.Nodes[graph.StartEdgeId].Variables ?? [];
        var model = JsonSerializer.Serialize(new
        {
            start = graph.StartEdgeId.ToString(CultureInfo.InvariantCulture),
            version = graph.GraphVersion.ToString(CultureInfo.InvariantCulture),
            panorama = is360,
            cover = assets?.CoverPath == null ? null : EncodeRelativePath(assets.CoverPath),
            sidecars = assets?.Segments,
            allowBacktracking = !graph.Nodes.Values.Any(node => node.NoBacktracking || node.NoTutorial),
            allowProgress = !graph.Nodes.Values.Any(node => node.NoTutorial),
            variables = variables.Select(variable => new
            {
                id = variable.Id,
                value = variable.Value,
                random = variable.Type == 2,
                shown = variable.IsShown,
                name = variable.Name
            }),
            nodes = _nodes
        }, JsonSerializerOptions.Web);
        return HtmlPrefix + "\n" + StoryDeclaration + model + HtmlSuffix + InteractivePanoramaPlayer.Script +
               InteractiveVideoExtrasPlayer.Script + "</script></body></html>";
    }

    public static string SegmentPath(long cid) => $"videos/{cid.ToString(CultureInfo.InvariantCulture)}.mp4";

    public static IReadOnlySet<string> ReadSegmentFiles(TextReader html)
    {
        ArgumentNullException.ThrowIfNull(html);
        while (html.ReadLine() is { } line)
        {
            if (!line.StartsWith(StoryDeclaration, StringComparison.Ordinal)) continue;
            if (line[^1] != ';') break;

            var story = JsonSerializer.Deserialize<StoryMedia>(line.AsSpan(StoryDeclaration.Length..^1), JsonSerializerOptions.Web);
            if (story?.Nodes == null || story.Start == null || !story.Nodes.ContainsKey(story.Start)) break;

            var files = new HashSet<string>(StringComparer.Ordinal);
            foreach (var node in story.Nodes.Values)
            {
                if (node == null || !long.TryParse(node.Cid, NumberStyles.None, CultureInfo.InvariantCulture, out var cid) ||
                    cid <= 0 || node.Media != SegmentPath(cid))
                {
                    throw new InvalidDataException("An interactive node has an invalid media reference.");
                }

                files.Add(Path.GetFileName(node.Media));
            }

            return files;
        }

        throw new InvalidDataException("The player does not contain a readable interactive story.");
    }

    private sealed record StoryMedia(string Start, Dictionary<string, NodeMedia> Nodes);
    private sealed record NodeMedia(string Cid, string Media);

    private static Dictionary<string, int> GetVariableTypes(InteractiveVideoNode root)
    {
        if (root.HasHiddenVariables && root.Variables == null) throw Unsupported();
        var types = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var variable in root.Variables ?? [])
        {
            if (!IsVariableName(variable.Id) || !types.TryAdd(variable.Id, variable.Type) ||
                variable.Type is not (1 or 2) || variable.SkipOverwrite != 0 || !double.IsFinite(variable.Value))
                throw Unsupported();
        }

        return types;
    }

    private static void ValidateVariables(InteractiveVideoNode node, Dictionary<string, int> types)
    {
        if (node.HasHiddenVariables && node.Variables == null) throw Unsupported();
        var variables = node.Variables ?? [];
        if (variables.Count != types.Count) throw Unsupported();
        foreach (var variable in variables)
        {
            if (!types.TryGetValue(variable.Id, out var type) || type != variable.Type || variable.SkipOverwrite != 0)
                throw Unsupported();
        }
    }

    private static void ValidateQuestion(InteractiveVideoQuestion question)
    {
        if (question.Type is not (0 or 1 or 2) || question.Duration is 0 or < -1 ||
            question.PauseVideo is not (0 or 1) || question.Choices.Any(choice => choice.IsHidden) ||
            !HasUsablePositions(question)) throw Unsupported();
        if (question.Type == 0 && (question.Duration != -1 || question.PauseVideo != 0 || question.Choices.Count != 1 ||
                                   !string.IsNullOrWhiteSpace(question.Choices[0].Condition))) throw Unsupported();
        if (question.Type != 0 && question.PauseVideo == 0 &&
            (question.Duration < 1 || question.StartTimeR != question.Duration)) throw Unsupported();
        if (question.Duration > 0 && question.Choices.Count(choice => choice.IsDefault) != 1) throw Unsupported();
    }

    private static bool IsVariableName(string name) => name.Length > 1 && name[0] == '$' &&
        name.Skip(1).All(character => char.IsAsciiLetterOrDigit(character) || character == '_');

    private static bool HasUsablePositions(InteractiveVideoQuestion question) =>
        question.Type != 2 || (question.Width > 0 && question.Height > 0 &&
            question.Choices.All(choice => choice.X is not null && choice.Y is not null &&
                double.IsFinite(choice.X.Value) && double.IsFinite(choice.Y.Value) &&
                choice.X >= 0 && choice.Y >= 0 && choice.X <= question.Width && choice.Y <= question.Height));

    private static string EncodeRelativePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (Path.IsPathRooted(path) || path.Contains('\\', StringComparison.Ordinal))
            throw new ArgumentException("Media paths must be relative forward-slash paths.", nameof(path));
        var parts = path.Split('/');
        if (parts.Any(part => string.IsNullOrWhiteSpace(part) || part is "." or ".." || part.Contains(':', StringComparison.Ordinal)))
            throw new ArgumentException("Media paths must stay within the player directory.", nameof(path));
        return string.Join('/', parts.Select(Uri.EscapeDataString));
    }

    private static NotSupportedException Unsupported() =>
        new("This interactive graph contains features the offline player cannot reproduce.");

    private const string HtmlPrefix = """
<!doctype html><html lang="zh"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>互动影片</title><style>body{font-family:system-ui,sans-serif;background:#17171d;color:#fff;max-width:960px;margin:2rem auto;padding:0 1rem}#stage{position:relative}video{display:block;width:100%;background:#000}video.panorama-controls{height:44px}#panorama{display:block;width:100%;aspect-ratio:16/9;background:#000;touch-action:none;cursor:grab}#panorama[hidden]{display:none}#panorama:active{cursor:grabbing}button{font:inherit;padding:.7rem 1rem;margin:.4rem .4rem .4rem 0;cursor:pointer}#overlay{position:absolute;inset:0;pointer-events:none}#overlay button{position:absolute;transform:translate(-50%,-50%);margin:0;pointer-events:auto;max-width:40%}#status{color:#ffcf8b}
#player:fullscreen{display:flex;flex-direction:column;background:#17171d;overflow:auto}
#player:fullscreen #screen{flex:1;min-height:0;container-type:size;display:grid;place-items:center}
#player:fullscreen #stage{width:min(100cqw,calc(100cqh * var(--aspect,1.77778)))}
#player:fullscreen #stage:has(.panorama-controls){width:min(100cqw,calc((100cqh - 44px) * 16 / 9))}
#player:fullscreen #controls{display:flex;flex-wrap:wrap;align-items:center;max-height:45vh;overflow:auto;padding:0 .75rem}
#player:fullscreen #choices{order:-1;width:100%}
#player:fullscreen #controls p{margin:.25rem .75rem .25rem 0}
#status:empty,#variables:empty{display:none}
</style></head><body>
<h1 id="title">互动影片</h1><img id="cover" hidden alt="影片封面" style="max-width:240px;max-height:160px"><div id="panoramaSetup" hidden><p>全景影片：请选择本作品文件夹内的 videos 文件夹。拖动画面可转动视角，滚轮可缩放。</p><label>选择 videos 文件夹 <input id="panoramaFiles" type="file" webkitdirectory multiple></label><p id="panoramaProblem" role="alert"></p></div><div id="player">
<div id="screen"><div id="stage"><canvas id="panorama" hidden tabindex="0" aria-label="全景画面，可拖动或使用方向键转动视角"></canvas><video id="video" controls controlslist="nofullscreen" playsinline></video><div id="danmaku" style="position:absolute;inset:0;overflow:hidden;pointer-events:none"></div><div id="subtitles" style="position:absolute;bottom:8%;left:8%;right:8%;text-align:center;white-space:pre-line;color:white;text-shadow:0 1px 3px black,0 0 4px black;pointer-events:none"></div><div id="overlay"></div></div></div>
<div id="controls"><button id="fullscreen" type="button" hidden>全屏</button><button id="toggleDanmaku" type="button" hidden>弹幕：开</button><button id="toggleSubtitle" type="button" hidden>字幕：开</button><p id="status" role="status"></p><p id="variables"></p><div id="choices"></div></div>
</div>
<button id="resume" type="button" hidden>继续上次剧情</button><button id="restart" type="button">从头开始</button><section id="historySection" hidden><h2>剧情回溯</h2><p>返回已看过的片段，重新选择剧情。</p><div id="history"></div></section><script>
""";

    private const string HtmlSuffix = """
;
const video=document.getElementById('video'),title=document.getElementById('title'),status=document.getElementById('status'),choices=document.getElementById('choices'),overlay=document.getElementById('overlay'),variableText=document.getElementById('variables'),historySection=document.getElementById('historySection'),historyView=document.getElementById('history'),resumeButton=document.getElementById('resume');
const storageKey='downkyi-interactive:v1:'+location.href.split('#')[0]+':'+story.version;
let current,values=Object.create(null),active=false,timedDefault=null,timer=null,deadline=0,timeline=[],savedProgress=readProgress(),pendingLoad=null,mediaReady=false,loadSequence=0,lastProgressSave=0;
const panorama=story.panorama?createPanorama(video,status,()=>{if(pendingLoad){const pending=pendingLoad;loadCurrent(pending.autoplay,pending.restore);}},stopPanorama):null;
const player=document.getElementById('player'),fullscreen=document.getElementById('fullscreen');
async function toggleFullscreen(){
 try{
  if(document.fullscreenElement===player)await document.exitFullscreen();
  else await player.requestFullscreen();
 }catch{status.textContent='无法切换全屏，请使用浏览器的全屏功能。';}
}
function revealChoices(){
 if(!active)return;
 if(document.fullscreenElement===video)document.exitFullscreen().catch(()=>{status.textContent='请退出视频全屏选择剧情。';});
 else if(video.webkitDisplayingFullscreen)video.webkitExitFullscreen?.();
 else choices.scrollIntoView({block:'nearest'});
}
if(document.fullscreenEnabled&&player.requestFullscreen){
 fullscreen.hidden=false;
 fullscreen.addEventListener('click',toggleFullscreen);
 video.addEventListener('dblclick',event=>{event.preventDefault();toggleFullscreen();});
 video.addEventListener('loadedmetadata',()=>{
  if(video.videoHeight)player.style.setProperty('--aspect',video.videoWidth/video.videoHeight);
 });
 document.addEventListener('fullscreenchange',()=>{
  fullscreen.textContent=document.fullscreenElement===player?'退出全屏':'全屏';
  revealChoices();
 });
}
video.addEventListener('webkitbeginfullscreen',revealChoices);
video.addEventListener('webkitendfullscreen',revealChoices);
function evaluate(e){
 if(typeof e==='number')return e;
 const op=e[0];if(op==='v')return values[e[1]];
 const a=evaluate(e[1]);if(op==='u!')return !a;if(op==='u-')return -a;if(op==='u+')return +a;
 if(op==='&&')return a&&evaluate(e[2]);if(op==='||')return a||evaluate(e[2]);const b=evaluate(e[2]);
 switch(op){case '+':return a+b;case '-':return a-b;case '*':return a*b;case '/':return a/b;case '%':return a%b;case '<':return a<b;case '>':return a>b;case '<=':return a<=b;case '>=':return a>=b;case '==':case '===':return a===b;case '!=':case '!==':return a!==b;default:throw Error('unknown operation');}
}
function resetValues(){values=Object.create(null);for(const v of story.variables)values[v.id]=v.value;}
function refreshRandom(){for(const v of story.variables)if(v.random)values[v.id]=Math.floor(Math.random()*100)+1;}
function showVariables(){variableText.textContent=story.variables.filter(v=>v.shown).map(v=>(v.name||v.id)+': '+values[v.id]).join('　');}
function validEntry(entry){if(!entry||typeof entry.id!=='string'||!Object.hasOwn(story.nodes,entry.id)||!entry.values||typeof entry.values!=='object'||!story.variables.every(v=>Object.hasOwn(entry.values,v.id)&&typeof entry.values[v.id]==='number'&&Number.isFinite(entry.values[v.id])))return false;const node=story.nodes[entry.id],phase=entry.phase??'video';if(!['video','choices','ended'].includes(phase)||entry.position!==undefined&&(typeof entry.position!=='number'||!Number.isFinite(entry.position)||entry.position<0))return false;if(phase==='choices'&&(!node.pause||node.type<=0||!node.choices.length)||phase==='ended'&&node.choices.length)return false;if(entry.remaining!==undefined&&entry.remaining!==null&&(typeof entry.remaining!=='number'||!Number.isFinite(entry.remaining)||entry.remaining<0||node.duration<=0||entry.remaining>node.duration))return false;return true;}
function copyValues(source){const result=Object.create(null);for(const v of story.variables)result[v.id]=source[v.id];return result;}
function readProgress(){if(!story.allowProgress)return null;try{const data=JSON.parse(localStorage.getItem(storageKey));if(!data||!Array.isArray(data.timeline)||data.timeline.length<1||data.timeline.length>300||!data.timeline.every(validEntry))return null;return data;}catch{return null;}}
function saveProgress(){if(!story.allowProgress||savedProgress)return;try{localStorage.setItem(storageKey,JSON.stringify({timeline}));}catch{status.textContent='无法保存播放进度。';}}
function savePlayhead(force=false){
 if(!story.allowProgress||savedProgress||!mediaReady||!timeline.length)return;
 const entry=timeline[timeline.length-1];
 if(Number.isFinite(video.currentTime))entry.position=Math.max(0,video.currentTime);
 const ended=!current.choices.length&&(video.ended||entry.phase==='ended');
 entry.phase=active&&current.pause?'choices':ended?'ended':'video';
 entry.remaining=entry.phase==='choices'&&timedDefault?Math.max(0,deadline-performance.now()):null;
 const now=performance.now();
 if(force||now-lastProgressSave>=1000){lastProgressSave=now;saveProgress();}
}
function renderHistory(){historyView.replaceChildren();historySection.hidden=!story.allowBacktracking||timeline.length<2;if(historySection.hidden)return;timeline.forEach((entry,index)=>{const button=document.createElement('button');button.type='button';button.textContent=(index+1)+'. '+(story.nodes[entry.id].title||'剧情片段');button.addEventListener('click',()=>backtrack(index));historyView.append(button);});}
function backtrack(index){if(!story.allowBacktracking||!timeline[index])return;const entry=timeline[index];timeline.splice(index);values=copyValues(entry.values);savedProgress=null;resumeButton.hidden=true;openNode(entry.id,true);}
function stopCountdown(){timedDefault=null;clearInterval(timer);timer=null;}
function clearChoices(){active=false;stopCountdown();choices.replaceChildren();overlay.replaceChildren();}
function returnToVideo(){
 if(!mediaReady||!timeline.length)return;
 const entry=timeline[timeline.length-1];
 if(!(active&&current.pause)&&entry.phase!=='ended')return;
 clearChoices();entry.phase='video';status.textContent='';savePlayhead(true);
}
function stopPanorama(){
 savePlayhead(true);mediaReady=false;loadSequence++;clearChoices();
 video.pause();video.removeAttribute('src');video.load();status.textContent='';
}
function loadCurrent(autoplay,restore=null){
 const sequence=++loadSequence;
 mediaReady=false;video.pause();
 if(panorama&&!panorama.ready()){
  pendingLoad={autoplay,restore};video.removeAttribute('src');video.load();
  status.textContent=document.getElementById('panoramaProblem').textContent?'':'请选择本作品的 videos 文件夹。';
  return;
 }
 pendingLoad=null;
 const play=()=>video.play().catch(()=>{
  if(sequence===loadSequence)status.textContent='请点击播放继续。';
 });
 video.addEventListener('loadedmetadata',()=>{
  if(sequence!==loadSequence)return;
  if(!restore){mediaReady=true;syncExtras();return;}
  const position=Math.max(0,restore.position??0);
  const limit=Number.isFinite(video.duration)?Math.max(0,video.duration-.05):position;
  const target=Math.min(position,limit);
  let finished=false;
  const finish=()=>{
   if(finished||sequence!==loadSequence)return;
   finished=true;mediaReady=true;status.textContent='';syncExtras();
   if(restore.phase==='choices'){showChoices(restore.remaining);return;}
   if(restore.phase==='ended'){status.textContent='剧情结束。';return;}
   if(autoplay)play();
  };
  if(target>0){
   status.textContent='正在恢复播放进度…';
   video.addEventListener('seeked',finish,{once:true});video.currentTime=target;
   if(!video.seeking)finish();
  }else finish();
 },{once:true});
 video.src=panorama?panorama.source(current.media):current.media;
 video.load();if(autoplay&&!restore)play();
}
function openNode(id,autoplay,reuseRandom=false,restore=null){clearChoices();current=story.nodes[id];if(!reuseRandom)refreshRandom();if(!story.allowBacktracking)timeline=[];timeline.push({id,values:copyValues(values),position:restore?.position??0,phase:restore?.phase??'video',remaining:restore?.remaining??null});if(timeline.length>300)timeline.shift();renderHistory();showVariables();status.textContent='';title.textContent=current.title||'互动影片';loadCurrent(autoplay,restore);saveProgress();}
function eligible(){return current.choices.filter(c=>c.condition===null||!!evaluate(c.condition));}
function select(choice){
 if(!active||!current.choices.includes(choice))return;
 const before=copyValues(values);
 for(const [id,op,expr] of choice.actions){
  const n=evaluate(expr),old=values[id];
  values[id]=op==='='?n:op==='+='?old+n:op==='-='?old-n:op==='*='?old*n:op==='/='?old/n:old%n;
  if(!Number.isFinite(values[id])){
   values=before;stopCountdown();status.textContent='剧情数值无效，无法继续。';return;
  }
 }
 openNode(choice.target,true);
}
function choiceButton(choice){const button=document.createElement('button');button.type='button';button.textContent=choice.text||'继续';button.addEventListener('click',()=>select(choice));return button;}
function showChoices(remaining=null){
 if(active)return;
 const visible=eligible();
 if(!visible.length){status.textContent='没有符合条件的剧情选项。';return;}
 active=true;
 if(current.type===0){select(visible[0]);return;}
 status.textContent='请选择接下来的剧情：';
 for(const choice of visible){
  choices.append(choiceButton(choice));
  if(choice.x!==null&&choice.y!==null){
   const button=choiceButton(choice);
   button.style.left=Math.max(5,Math.min(95,choice.x))+'%';
   button.style.top=Math.max(5,Math.min(95,choice.y))+'%';
   overlay.append(button);
  }
 }
 revealChoices();
 timedDefault=current.duration>0?visible.find(choice=>choice.isDefault):null;
 if(timedDefault&&current.pause){
  deadline=performance.now()+(remaining??current.duration);
  timer=setInterval(()=>{
   const left=Math.max(0,deadline-performance.now());
   status.textContent='请选择接下来的剧情：'+Math.ceil(left/1000)+' 秒';
   if(left<=0)select(timedDefault);else savePlayhead();
  },100);
 }
 savePlayhead(true);
}
video.addEventListener('timeupdate',()=>{
 if(!mediaReady)return;
 if(!current.pause&&current.type>0&&current.duration>0&&Number.isFinite(video.duration)){
  const remaining=(video.duration-video.currentTime)*1000;
  if(remaining<=current.startTimeR)showChoices();
  else if(active){clearChoices();status.textContent='';}
  if(timedDefault)status.textContent='请选择接下来的剧情：'+Math.ceil(Math.max(0,remaining)/1000)+' 秒';
 }
 savePlayhead();
});
video.addEventListener('ended',()=>{
 if(!mediaReady)return;
 if(!current.choices.length){clearChoices();status.textContent='剧情结束。';savePlayhead(true);return;}
 showChoices();
 if(timedDefault&&!current.pause)select(timedDefault);
});
video.addEventListener('error',()=>{status.textContent='无法播放此片段，请检查文件是否下载完成以及浏览器是否支持其编码。';});
resumeButton.addEventListener('click',()=>{if(!savedProgress)return;const progress=savedProgress;const entry=progress.timeline[progress.timeline.length-1];timeline=progress.timeline.slice(0,-1);values=copyValues(entry.values);savedProgress=null;resumeButton.hidden=true;openNode(entry.id,true,true,entry);});
document.getElementById('restart').addEventListener('click',()=>{savedProgress=null;resumeButton.hidden=true;timeline=[];resetValues();openNode(story.start,true);});
video.addEventListener('seeking',returnToVideo);
video.addEventListener('play',()=>{returnToVideo();if(savedProgress){savedProgress=null;resumeButton.hidden=true;saveProgress();}});
video.addEventListener('pause',()=>savePlayhead(true));video.addEventListener('seeked',()=>savePlayhead(true));window.addEventListener('pagehide',()=>savePlayhead(true));
resumeButton.hidden=!savedProgress;resetValues();openNode(story.start,false);
""";
}
