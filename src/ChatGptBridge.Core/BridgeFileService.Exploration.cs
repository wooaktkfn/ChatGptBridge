using System.Diagnostics;
using System.IO.Enumeration;
using System.Text;
using System.Text.Json.Nodes;
using ChatGptBridge.Contracts;

namespace ChatGptBridge.Core;

public sealed partial class BridgeFileService
{
    private const int ExplorationPageBytes=64*1024, ExplorationEntries=4096, ExplorationFiles=64;
    private const int ExplorationCursorLimit=32, ExplorationFrameLimit=256, ExplorationDepth=128;
    private readonly Dictionary<string,Exploration> explorationCursors=[];
    private ITimer? explorationTimer;

    private ToolResult List(JsonObject a,CancellationToken ct)=>Explore(a,"list",ct);
    private ToolResult Find(JsonObject a,CancellationToken ct)=>Explore(a,"find",ct);
    private ToolResult Search(JsonObject a,CancellationToken ct)=>Explore(a,"search",ct);

    private ToolResult Explore(JsonObject a,string kind,CancellationToken ct)
    {
        var directory=PathPolicy.Relative(a["directory"]?.GetValue<string>()??"",true);
        var recursive=kind!="list"||(a["recursive"]?.GetValue<bool>()??false);
        var pattern=kind=="list"?"*":kind=="find"?Required(a,"pattern"):a["pattern"]?.GetValue<string>()??"*";
        if(pattern.Length is 0 or >256||pattern.Any(c=>c<32||"/\\:<>\"|".Contains(c)))throw new FilePolicyException("INVALID_ARGUMENT","Pattern must be a filename glob of at most 256 characters using * and ?.");
        var query=kind=="search"?Required(a,"query"):"";
        if(query.Length>1024||query.Any(c=>char.IsControl(c)&&c!='\t'))throw new FilePolicyException("INVALID_ARGUMENT","Search query must be a single line of at most 1024 characters.");
        PruneExploration();
        explorationTimer??=options.TimeProvider.CreateTimer(_=>
        {
            if(!gate.Wait(0))return;
            try{if(!disposed)PruneExploration();}finally{gate.Release();}
        },null,TimeSpan.FromMinutes(1),TimeSpan.FromMinutes(1));
        var cursor=a["cursor"]?.GetValue<string>(); Exploration scan;
        if(cursor!=null)
        {
            if(!explorationCursors.TryGetValue(cursor,out scan!)||scan.Kind!=kind||scan.Directory!=directory||scan.Recursive!=recursive||scan.Pattern!=pattern||scan.Query!=query)
                throw new FilePolicyException("INVALID_CURSOR","Cursor is invalid, expired, or belongs to different search arguments.");
            explorationCursors.Remove(cursor);
        }
        else
        {
            scan=new(kind,directory,recursive,pattern,query,options.TimeProvider.GetUtcNow());
            try {PushDirectory(scan,Path.Combine(root,directory));}catch {scan.Dispose();throw;}
        }
        try
        {
            var results=new JsonArray();var bytes=1024;var entries=0;var files=0;var chars=0;var watch=Stopwatch.StartNew();
            var resultLimit=kind=="search"?100:200;
            while(results.Count<resultLimit&&entries<ExplorationEntries&&files<(kind=="search"?ExplorationFiles:ExplorationEntries)&&chars<4*1024*1024&&watch.ElapsedMilliseconds<200)
            {
                ct.ThrowIfCancellationRequested();JsonNode? result=scan.Pending;scan.Pending=null;
                if(result==null&&scan.SearchFile!=null)
                {
                    try
                    {
                        var file=scan.SearchFile;
                        result=file.Step(query,ref chars,watch,ct);
                        if(file.Finished){file.Dispose();scan.SearchFile=null;}
                        else if(result==null)break;
                    }
                    catch(Exception e) when(SkippableExploration(e)) {scan.SearchFile?.Dispose();scan.SearchFile=null;}
                }
                if(result==null&&scan.SearchFile==null)
                {
                    if(scan.Frames.Count==0)break;
                    string? entry=null;
                    try
                    {
                        var frame=scan.Frames.Peek();
                        if(frame.Entries.MoveNext())entry=frame.Entries.Current;
                        else {scan.Frames.Pop().Dispose();continue;}
                    }
                    catch(Exception e) when(SkippableExploration(e)){scan.Frames.Pop().Dispose();continue;}
                    entries++;
                    if(entry==null)continue;
                    try
                    {
                        var folder=(File.GetAttributes(entry)&FileAttributes.Directory)!=0;
                        var relative=Path.GetRelativePath(root,entry).Replace('\\','/');
                        if(kind=="search")PathPolicy.Relative(relative,folder);else PathPolicy.RelativeArtifact(relative,folder);
                        if(folder)
                        {
                            if(recursive)
                            {
                                if(scan.Frames.Count<ExplorationDepth)PushDirectory(scan,entry);
                                else scan.Truncated=true;
                            }
                            continue;
                        }
                        if(!FileSystemName.MatchesSimpleExpression(pattern,Path.GetFileName(entry),true))continue;
                        files++;
                        if(kind=="search")scan.SearchFile=OpenSearchFile(entry,relative);
                        else {using var parents=fs!.LockParent(entry);using var input=fs.OpenRead(entry,out _);result=JsonValue.Create(relative);}
                    }
                    catch(Exception e) when(SkippableExploration(e))
                    {
                        if(e is FilePolicyException {Code:"LIMIT_EXCEEDED" or "FILE_TOO_LARGE"})scan.Truncated=true;
                        continue;
                    }
                }
                if(result==null)continue;
                var size=Encoding.UTF8.GetByteCount(result.ToJsonString())+1;
                if(bytes+size>ExplorationPageBytes){scan.Pending=result;break;}
                results.Add(result);bytes+=size;
            }
            string? next=null;
            if(scan.Frames.Count!=0||scan.SearchFile!=null||scan.Pending!=null)
            {
                EnsureExplorationCapacity(scan,0);
                next=Token();explorationCursors.Add(next,scan);
            }
            else scan.Dispose();
            return ToolResult.Ok(new(){[kind=="search"?"matches":"files"]=results,["cursor"]=next,["truncated"]=scan.Truncated});
        }
        catch {scan.Dispose();throw;}
    }

    private void PushDirectory(Exploration scan,string full)
    {
        EnsureExplorationCapacity(scan,1);
        var held=fs!.LockDirectory(full);
        try
        {
            var entries=Directory.EnumerateFileSystemEntries(full,"*",new EnumerationOptions{AttributesToSkip=0,IgnoreInaccessible=false,ReturnSpecialDirectories=false}).GetEnumerator();
            scan.Frames.Push(new(entries,held));
        }
        catch {held.Dispose();throw;}
    }
    private void EnsureExplorationCapacity(Exploration current,int extraFrames)
    {
        while(explorationCursors.Count>=ExplorationCursorLimit||explorationCursors.Values.Sum(c=>c.Frames.Count)+current.Frames.Count+extraFrames>ExplorationFrameLimit)
        {
            if(explorationCursors.Count==0)throw new FilePolicyException("LIMIT_EXCEEDED","Exploration handle capacity reached. Narrow the requested directory.");
            var oldest=explorationCursors.MinBy(p=>p.Value.Created);explorationCursors.Remove(oldest.Key);oldest.Value.Dispose();
        }
    }
    private void PruneExploration()
    {
        var now=options.TimeProvider.GetUtcNow();
        foreach(var pair in explorationCursors.Where(p=>now-p.Value.Created>TimeSpan.FromMinutes(15)).ToArray()){explorationCursors.Remove(pair.Key);pair.Value.Dispose();}
    }
    private void DisposeExploration(){explorationTimer?.Dispose();foreach(var scan in explorationCursors.Values)scan.Dispose();explorationCursors.Clear();}
    private static bool SkippableExploration(Exception e)=>e is IOException or UnauthorizedAccessException or DecoderFallbackException || e is FilePolicyException {Code:"PATH_DENIED" or "UNSUPPORTED_FILE_TYPE" or "UNSUPPORTED_ENCODING" or "FILE_TOO_LARGE" or "LIMIT_EXCEEDED"};

    private SearchFile OpenSearchFile(string full,string relative)
    {
        var parents=fs!.LockParent(full);FileStream? input=null;
        try
        {
            input=fs.OpenRead(full,out _);
            if(input.Length>options.MaxReadFileBytes)throw new FilePolicyException("FILE_TOO_LARGE","Search file exceeds the configured text read ceiling.");
            var prefix=new byte[Math.Min(4,input.Length)];input.ReadExactly(prefix);
            var format=TextBytes.Detect(prefix);input.Position=format.Preamble.Length;
            return new(relative,input,parents,format);
        }
        catch{input?.Dispose();parents.Dispose();throw;}
    }
    private sealed class Exploration(string kind,string directory,bool recursive,string pattern,string query,DateTimeOffset created):IDisposable
    {
        public string Kind {get;}=kind;
        public string Directory {get;}=directory;
        public bool Recursive {get;}=recursive;
        public string Pattern {get;}=pattern;
        public string Query {get;}=query;
        public DateTimeOffset Created {get;}=created;
        public Stack<ExplorationFrame> Frames {get;}=[];
        public SearchFile? SearchFile;
        public JsonNode? Pending;
        public bool Truncated;
        public void Dispose(){SearchFile?.Dispose();SearchFile=null;while(Frames.TryPop(out var frame))frame.Dispose();}
    }
    private sealed record ExplorationFrame(IEnumerator<string> Entries,IDisposable Lock):IDisposable
    {
        public void Dispose(){Entries.Dispose();Lock.Dispose();}
    }
    private sealed class SearchFile:IDisposable
    {
        private readonly string path;
        private readonly FileStream input;
        private readonly IDisposable parents;
        private readonly TextBytes format;
        private readonly char[] buffer=new char[16384];
        private StreamReader reader;
        private readonly StringBuilder preview=new(512);
        private int position,count,matched;
        private int[]? prefix;
        private long line=1;
        private bool validated,hit,skipLf;
        public bool Finished {get;private set;}
        public SearchFile(string path,FileStream input,IDisposable parents,TextBytes format)
        {
            this.path=path;this.input=input;this.parents=parents;this.format=format;
            reader=NewReader();
        }
        private StreamReader NewReader()=>new(input,format.Codec,false,16384,true);
        public JsonNode? Step(string query,ref int chars,Stopwatch watch,CancellationToken ct)
        {
            // Validate the complete file before exposing even a matching first line. Both
            // passes retain the same protected file and ancestor handles across pages.
            while(!validated&&chars<4*1024*1024&&watch.ElapsedMilliseconds<200)
            {
                ct.ThrowIfCancellationRequested();var n=reader.Read(buffer,0,buffer.Length);chars+=n;
                if(n!=0){TextBytes.ValidateText(buffer.AsSpan(0,n));continue;}
                reader.Dispose();input.Position=format.Preamble.Length;reader=NewReader();validated=true;
            }
            if(!validated)return null;
            prefix??=BuildPrefix(query);
            while(chars<4*1024*1024&&watch.ElapsedMilliseconds<200)
            {
                ct.ThrowIfCancellationRequested();
                if(position==count)
                {
                    count=reader.Read(buffer,0,buffer.Length);position=0;
                    if(count==0){Finished=true;return hit?Match():null;}
                }
                var c=buffer[position++];chars++;
                if(skipLf){skipLf=false;if(c=='\n')continue;}
                if(c is '\r' or '\n')
                {
                    var result=hit?Match():null;line++;matched=0;hit=false;preview.Clear();skipLf=c=='\r';
                    if(result!=null)return result;
                    continue;
                }
                if(preview.Length==512&&!hit)preview.Remove(0,64);
                if(preview.Length<512)preview.Append(c);
                if(hit)continue;
                while(matched>0&&query[matched]!=c)matched=prefix[matched-1];
                if(query[matched]==c)matched++;
                if(matched==query.Length){hit=true;matched=prefix[matched-1];}
            }
            return null;
        }
        private JsonObject Match()=>new(){["path"]=path,["line"]=line,["preview"]=SafePreview(preview.ToString())};
        private static string SafePreview(string text)
        {
            if(text.Length>0&&char.IsHighSurrogate(text[^1]))text=text[..^1];
            if(text.Length>0&&char.IsLowSurrogate(text[0]))text=text[1..];
            return text;
        }
        private static int[] BuildPrefix(string query)
        {
            var result=new int[query.Length];for(var i=1;i<query.Length;i++){var j=result[i-1];while(j>0&&query[i]!=query[j])j=result[j-1];if(query[i]==query[j])j++;result[i]=j;}return result;
        }
        public void Dispose(){reader.Dispose();input.Dispose();parents.Dispose();}
    }
}
