using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace AnimeTracker {
public partial class TrackerService {
 readonly Dictionary<int,DateTime> catalogRecoveryChecked=new Dictionary<int,DateTime>();
 static int CatalogKey(Anime anime) {return anime.CatalogId>0?anime.CatalogId:anime.MalId;}
 static bool SameName(string left,string right) {return !String.IsNullOrWhiteSpace(right)&&String.Equals(left,right,StringComparison.OrdinalIgnoreCase);}
 static bool MissingCatalog(Anime anime) {
  return anime.CatalogId==0||String.IsNullOrWhiteSpace(anime.CoverUrl)||String.IsNullOrWhiteSpace(anime.Genres)||String.IsNullOrWhiteSpace(anime.Japanese)||String.IsNullOrWhiteSpace(anime.Romaji)||SameName(anime.Title,anime.English)||SameName(anime.Title,anime.Romaji);
 }
 bool CatalogRecoveryDue(Anime anime,DateTime now,bool force) {
  DateTime checkedAt;return CatalogKey(anime)>0&&MissingCatalog(anime)&&(force||!catalogRecoveryChecked.TryGetValue(CatalogKey(anime),out checkedAt)||now-checkedAt>=TimeSpan.FromHours(6));
 }
 static bool CatalogField(ref string current,string fresh) {if(String.IsNullOrWhiteSpace(fresh)||current==fresh)return false;current=fresh;return true;}
 static bool ApplyCatalog(Anime anime,CatalogEntry entry) {
  // A MAL ID is a lookup candidate, never proof that Shikimori uses the same ID.
  if(entry.Id!=CatalogKey(anime)||(anime.MalId>0&&entry.MalId!=anime.MalId))return false;
  bool rename=new[]{anime.English,anime.Romaji,anime.Japanese,entry.English,entry.Romaji,entry.Japanese}.Any(name=>SameName(anime.Title,name));
  bool changed=false;if(anime.CatalogId==0){anime.CatalogId=entry.Id;changed=true;}
  if(rename)changed=CatalogField(ref anime.Title,entry.Russian)||changed;
  changed=CatalogField(ref anime.English,entry.English)||changed;changed=CatalogField(ref anime.Japanese,entry.Japanese)||changed;
  changed=CatalogField(ref anime.Romaji,entry.Romaji)||changed;changed=CatalogField(ref anime.CoverUrl,entry.CoverUrl)||changed;
  return CatalogField(ref anime.Genres,entry.Genres)||changed;
 }
 public async Task RefreshMetadata(IEnumerable<int> source,CancellationToken token) {
  await catalogGate.WaitAsync(token);int version=generation;
  try {
   var ids=source.Where(id=>id>0).Distinct().ToArray();
   for(int offset=0;offset<ids.Length;offset+=50){token.ThrowIfCancellationRequested();var batch=ids.Skip(offset).Take(50).ToArray();var entries=await catalog.ByIds(batch,token);token.ThrowIfCancellationRequested();if(version!=generation)return;
    var next=new Dictionary<int,CatalogEntry>(Metadata);foreach(var entry in entries.Where(e=>batch.Contains(e.Id)))next[entry.Id]=entry;SaveMetadata(next,Files.Metadata);Metadata=next;
   }
  } finally {catalogGate.Release();}
 }
 public async Task RefreshEpisodes(bool force,CancellationToken token,Func<bool> canApply=null) {
  if(ReadOnly||(canApply!=null&&!canApply()))return;
  if(!await catalogGate.WaitAsync(0,token))return;int version=generation;
  try {
   var now=utcNow();var ids=Library.Items.Where(a=>CatalogRecoveryDue(a,now,force)||(a.CatalogId>0&&(EpisodeUpdates.Due(a,now)||((a.Status=="watching"||a.Status=="planned")&&(force||!Schedule.ContainsKey(a.CatalogId)||now-Schedule[a.CatalogId].Checked>=TimeSpan.FromHours(6)))))).Select(CatalogKey).Distinct().ToArray();
   for(int offset=0;offset<ids.Length;offset+=50){token.ThrowIfCancellationRequested();var batch=ids.Skip(offset).Take(50).ToArray();var entries=await catalog.ByIds(batch,token);token.ThrowIfCancellationRequested();
    if(version!=generation||ReadOnly||(canApply!=null&&!canApply()))return;ApplyEpisodes(entries.Where(e=>batch.Contains(e.Id)).ToList(),utcNow());foreach(var id in batch)catalogRecoveryChecked[id]=utcNow();
   }
  } finally {catalogGate.Release();}
 }
 void ApplyEpisodes(List<CatalogEntry> entries,DateTime now) {
  // Snapshot after await; keep live objects so open rows/cards stay valid.
  var next=new Library{Left=Library.Left,Top=Library.Top,Items=Library.Items.Select(a=>a.Copy()).ToList()};bool changed=false;
  foreach(var anime in next.Items){var entry=entries.FirstOrDefault(e=>e.Id==CatalogKey(anime)&&(anime.MalId==0||e.MalId==anime.MalId));if(entry!=null){changed=ApplyCatalog(anime,entry)||changed;changed=EpisodeUpdates.Apply(anime,entry,now)||changed;}}
  var schedule=new Dictionary<int,ScheduleEntry>(Schedule);foreach(var entry in entries)schedule[entry.Id]=new ScheduleEntry{Id=entry.Id,Next=entry.NextEpisodeAt,Status=entry.AiringStatus,Checked=now};
  // Schedule is a rebuildable cache, not a transaction with the personal library.
  CalendarNotes.Save(schedule,Files.Schedule);if(changed)next.Save(LibraryPath);
  if(changed)for(int i=0;i<Library.Items.Count;i++)Library.Items[i].CopyFrom(next.Items[i]);
  Schedule=schedule;foreach(var entry in entries)Metadata[entry.Id]=entry;Notify();
 }
 static Dictionary<int,CatalogEntry> ReadMetadata(string path) {
  var result=new Dictionary<int,CatalogEntry>();try{if(File.Exists(path))foreach(var x in XElement.Load(path).Elements("anime")){int id=(int)x.Attribute("id");result[id]=new CatalogEntry{Id=id,Kind=(string)x.Attribute("kind")??"",Duration=(int?)x.Attribute("duration")??0,Episodes=(int?)x.Attribute("episodes")??0,EpisodesAired=(int?)x.Attribute("aired")??0,AiringStatus=(string)x.Attribute("status")??"",Genres=(string)x.Attribute("genres")??""};}}catch{result.Clear();}return result;
 }
 static void SaveMetadata(Dictionary<int,CatalogEntry> entries,string path) {
  new XElement("evening",entries.Values.Select(e=>new XElement("anime",new XAttribute("id",e.Id),new XAttribute("kind",e.Kind),new XAttribute("duration",e.Duration),new XAttribute("episodes",e.Episodes),new XAttribute("aired",e.EpisodesAired),new XAttribute("status",e.AiringStatus),new XAttribute("genres",e.Genres)))).Save(path+".tmp");
  if(File.Exists(path))File.Replace(path+".tmp",path,path+".bak");else File.Move(path+".tmp",path);
 }
}
}
