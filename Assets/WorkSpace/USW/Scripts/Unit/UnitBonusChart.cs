using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using Cysharp.Threading.Tasks;
using GGD.BackendCharts;
using LitJson;
using UnityEngine;

public enum UnitBonusEffectType { StatModifierBonus, EveryNthCycleBonus }
public static class UnitBonusChart
{
    static Dictionary<string,List<UnitLevelBonusDefinition>> definitions;
    public sealed class Presentation { public string Text, EffectLink; public bool HighlightNumbers, LinkTerms; }
    static Dictionary<string,Presentation> presentations=new();
    static JsonData source; static string locale; // Texts are rebuilt from the same rows after a language change.
    public static Presentation GetPresentation(string key,int level)
    {
        if(source!=null&&locale!=L10n.CurrentLocale){presentations=ParsePresentations(source);locale=L10n.CurrentLocale;}
        return presentations.TryGetValue(key+"/"+level,out var value)?value:null;
    }
#if UNITY_EDITOR || DEVELOPMENT_BUILD || INTERNAL_TEST_BUILD
    public const string ChartName="DEV_UnitLevelBonuses";
#else
    public const string ChartName="LIVE_UnitLevelBonuses";
#endif
    public static bool IsLoaded=>definitions!=null;
    public static async UniTask InitializeAsync(CancellationToken token)
    {
        if(definitions!=null)return;
        var rows=await BackendChartReader.ReadAsync(ChartName,token);
        var parsed=Parse(rows);var text=ParsePresentations(rows);token.ThrowIfCancellationRequested();definitions=parsed;presentations=text;source=rows;locale=L10n.CurrentLocale;
    }
    /// <summary>
    /// Returns the chart bonuses for a unit key. Units the chart does not list (e.g. tutorial-only
    /// copies such as TutorialUnit_Betan) keep their authored SO bonuses instead of failing Init.
    /// </summary>
    public static List<UnitLevelBonusDefinition> Resolve(string key,List<UnitLevelBonusDefinition> fallback)
    {
        if(definitions==null)return fallback;
        return definitions.TryGetValue(key,out var value)?value:fallback;
    }
    /// <summary>Levels that carry a bonus, ascending. Same source rule as <see cref="Resolve"/>.</summary>
    public static List<int> Levels(string key,List<UnitLevelBonusDefinition> fallback)
    {
        var levels=new List<int>();
        foreach(var bonus in Resolve(key,fallback))levels.Add(bonus.Level);
        levels.Sort();return levels;
    }
    public static void Clear(){definitions=null;presentations.Clear();source=null;}
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void Reset()=>Clear();
    static string Text(JsonData r,string k)=>r.ContainsKey(k)&&r[k]!=null?r[k].ToString():"";
    static float Number(JsonData r,string k){if(!float.TryParse(Text(r,k),NumberStyles.Float,CultureInfo.InvariantCulture,out var v)||float.IsNaN(v)||float.IsInfinity(v)||v<0)throw new FormatException(k);return v;}
    static int Integer(JsonData r,string k){float v=Number(r,k);if(v>100000||v!=Math.Floor(v))throw new FormatException(k);return (int)v;}
    public static Dictionary<string,List<UnitLevelBonusDefinition>> Parse(JsonData rows)
    {
        rows=UnitBonusTableV2.Expand(rows);
        if(rows==null||!rows.IsArray||rows.Count==0)throw new FormatException("Bonus rows missing");
        var result=new Dictionary<string,List<UnitLevelBonusDefinition>>();var counts=new Dictionary<string,SortedDictionary<int,UnitLevelBonusPart>>();
        foreach(JsonData row in rows){
            if(Text(row,"RecordType")=="Description")continue;
            if(Text(row,"RecordType")!="" && Text(row,"RecordType")!="Part")throw new FormatException("Bonus row type");
            string key=Text(row,"UnitKey"),type=Text(row,"EffectType");int level=Integer(row,"Level"),index=Integer(row,"PartIndex");
            if(string.IsNullOrWhiteSpace(key)||level<1||level>1000)throw new FormatException("Bonus key/level");
            if(!Enum.TryParse<UnitBonusEffectType>(type,out var effect)||!Enum.IsDefined(typeof(UnitBonusEffectType),effect)||effect.ToString()!=type)throw new FormatException("EffectType");
            UnitLevelBonusPart part;
            if(effect==UnitBonusEffectType.StatModifierBonus){
                string stat=Text(row,"Stat"),mode=Text(row,"ValueMode");float value=Number(row,"Value");
                var mapped=(stat,mode) switch {
                    ("Attack","Flat")=>UnitBonusStat.AttackFlat,("Attack","Percent")=>UnitBonusStat.AttackPercent,
                    ("BasicAttackFrequency","Flat")=>UnitBonusStat.BasicAttackFrequencyFlat,("BasicAttackFrequency","Percent")=>UnitBonusStat.BasicAttackFrequencyPercent,
                    ("CriticalChance","PercentagePoints")=>UnitBonusStat.CriticalChancePoints,("CriticalDamage","PercentagePoints")=>UnitBonusStat.CriticalDamagePoints,
                    ("SkillCooldownReduction","Flat")=>UnitBonusStat.SkillCooldownFlat,("SkillCooldownReduction","Percent")=>UnitBonusStat.SkillCooldownPercent,
                    ("FoodProduction","Flat")=>UnitBonusStat.FoodFlat,("FoodProduction","Percent")=>UnitBonusStat.FoodPercent,
                    ("MaxDroneCount","Flat")=>UnitBonusStat.DroneCountFlat,
                    ("ChargeAttackReduction","Flat")=>UnitBonusStat.ChargeAttackReductionFlat,
                    ("HackingCapacity","Flat")=>UnitBonusStat.HackingCapacityFlat,
                    ("HackingPostSpeed","Percent")=>UnitBonusStat.HackingPostSpeedPercent,
                    ("HackingPostDuration","Flat")=>UnitBonusStat.HackingPostDuration,
                    ("HackingStackDamage","Percent")=>UnitBonusStat.HackingStackDamagePercent,
                    ("RecoveryNextBasic","Percent")=>UnitBonusStat.RecoveryNextBasicPercent,
                    ("TimeRecovery","Percent")=>UnitBonusStat.TimeRecoveryPercent,
                    ("BasicDamage","Percent")=>UnitBonusStat.BasicDamagePercent,
                    ("FoodSpeed","Percent")=>UnitBonusStat.FoodSpeedPercent,
                    ("BossFoodSeconds","Flat")=>UnitBonusStat.BossFoodSeconds,
                    ("FoodFifthMultiplier","Flat")=>UnitBonusStat.FoodFifthMultiplier,
                    ("ChiefCooldown","Percent")=>UnitBonusStat.ChiefCooldownPercent,
                    ("ChiefStartsReady","Flat")=>UnitBonusStat.ChiefStartsReady,
                    ("ChiefGlobalAttack","Percent")=>UnitBonusStat.ChiefGlobalAttackPercent,
                    ("ChiefSpeed","Percent")=>UnitBonusStat.ChiefSpeedPercent,
                    ("ChiefSpeedDuration","Flat")=>UnitBonusStat.ChiefSpeedDuration,
                    ("ChiefDamageTaken","Percent")=>UnitBonusStat.ChiefDamageTakenPercent,
                    ("ChiefDamageTakenDuration","Flat")=>UnitBonusStat.ChiefDamageTakenDuration,
                    ("HackingProducedNormal","Flat")=>UnitBonusStat.HackingProducedNormal,
                    ("HackingProducedRare","Flat")=>UnitBonusStat.HackingProducedRare,
                    ("HackingProducedEpic","Flat")=>UnitBonusStat.HackingProducedEpic,
                    ("HackingProducedLegend","Flat")=>UnitBonusStat.HackingProducedLegend,
                    ("HackingConsumedNormal","Flat")=>UnitBonusStat.HackingConsumedNormal,
                    ("HackingConsumedRare","Flat")=>UnitBonusStat.HackingConsumedRare,
                    ("HackingConsumedEpic","Flat")=>UnitBonusStat.HackingConsumedEpic,
                    ("HackingConsumedLegend","Flat")=>UnitBonusStat.HackingConsumedLegend,
                    _=>throw new FormatException("Stat/mode")};
                string owner = stat.StartsWith("Chief") ? "AlphanChief"
                    : stat=="ChargeAttackReduction" || stat=="HackingCapacity" || stat.StartsWith("HackingProduced") || stat.StartsWith("HackingPost") ? "UnitData_Deltan"
                    : stat=="HackingStackDamage" || stat.StartsWith("HackingConsumed") ? "UnitData_Gamman"
                    : stat=="RecoveryNextBasic" || stat=="TimeRecovery" || stat=="BasicDamage" ? "UnitData_Disigman"
                    : stat=="FoodSpeed" || stat=="BossFoodSeconds" || stat=="FoodFifthMultiplier" ? "UnitData_Zeltan" : null;
                if (owner!=null && key!=owner || key=="AlphanChief" && !stat.StartsWith("Chief")) throw new FormatException("Stat owner");
                if ((stat=="ChargeAttackReduction" || stat=="HackingCapacity" || stat.StartsWith("HackingProduced") || stat.StartsWith("HackingConsumed")) && (value!=Math.Floor(value)||value>10000)
                    || stat=="ChiefStartsReady" && value!=0 && value!=1 || stat=="ChiefCooldown" && value>=100) throw new FormatException("Stat value");
                if(mapped==UnitBonusStat.DroneCountFlat&&(value!=Math.Floor(value)||value>10000)||mapped==UnitBonusStat.SkillCooldownPercent&&value>=100)throw new FormatException("Stat value");
                part=new StatModifierBonus {Stat=mapped,Value=mode=="Flat"?value:value/100f};
            }else{
                int every=Integer(row,"Every");float damage=Number(row,"DamageBonusPercent"),reduction=Number(row,"ChargeReductionPercent");
                if(key!="UnitData_Betan"||Text(row,"CycleId")!="basic_skill"||every<1||reduction>=100)throw new FormatException("Cycle parameters");
                part=new EveryNthCycleBonus{CycleId="basic_skill",Every=every,DamageBonusRatio=damage/100f,ChargeTimeMultiplier=1-reduction/100f};
            }
            if(!result.TryGetValue(key,out var list)){list=new List<UnitLevelBonusDefinition>();result.Add(key,list);}
            var definition=list.Find(x=>x.Level==level);if(definition==null){definition=new UnitLevelBonusDefinition{Level=level,BonusId=Text(row,"BonusId")!=""?Text(row,"BonusId"):UnitBonusTableV2.LegacyId(key,level),Description=Text(row,"BonusId")!=""?Text(row,"Description"):""};list.Add(definition);}
            string group=key+"/"+level;if(!counts.ContainsKey(group))counts.Add(group,new SortedDictionary<int,UnitLevelBonusPart>());counts[group].Add(index,part);
            string label=Text(row,"Stat") switch {"Attack"=>"공격력","BasicAttackFrequency"=>"일반 공격속도","CriticalChance"=>"치명타 확률","CriticalDamage"=>"치명타 피해","SkillCooldownReduction"=>"스킬 쿨타임 감소","FoodProduction"=>"초당 식량 생산","MaxDroneCount"=>"최대 드론 수","ChargeAttackReduction"=>"스킬 충전 필요 공격 횟수 감소","HackingCapacity"=>"공유 해킹 최대 스택 증가 (델탕 중 최댓값)","HackingPostSpeed"=>"해킹 후 자신의 공격속도 증가","HackingPostDuration"=>"해킹 후 공격속도 지속시간 (초)","HackingStackDamage"=>"해킹 스택 부분 피해 증가","RecoveryNextBasic"=>"시간 회복 후 다음 정규 일반공격 피해 증가","TimeRecovery"=>"시간 회복량 증가","BasicDamage"=>"일반공격 피해 증가","FoodSpeed"=>"자체 식량 생산속도 증가","BossFoodSeconds"=>"보스 처치 시 자체 식량 지급 (초분)","FoodFifthMultiplier"=>"매 5번째 자체 식량 배율 (높은 레벨로 교체)","ChiefCooldown"=>"알팡 액티브 쿨타임 감소","ChiefStartsReady"=>"알팡 전투 시작 충전 (1=완료)","ChiefGlobalAttack"=>"알팡 전체 유닛 공격력 증가","ChiefSpeed"=>"알팡 스킬 후 전체 유닛 공격속도 증가","ChiefSpeedDuration"=>"알팡 공격속도 지속시간 (초)","ChiefDamageTaken"=>"알팡 집결 적중 후 보스 받는 피해 증가","ChiefDamageTakenDuration"=>"알팡 받는 피해 증가 지속시간 (초)","HackingProducedNormal"=>"노말 해킹 추가 생산","HackingProducedRare"=>"레어 해킹 추가 생산","HackingProducedEpic"=>"에픽 해킹 추가 생산","HackingProducedLegend"=>"전설 해킹 추가 생산","HackingConsumedNormal"=>"노말 해킹 추가 소모 한도","HackingConsumedRare"=>"레어 해킹 추가 소모 한도","HackingConsumedEpic"=>"에픽 해킹 추가 소모 한도","HackingConsumedLegend"=>"전설 해킹 추가 소모 한도",_=>""};
            string suffix=Text(row,"ValueMode") switch {"Percent"=>"%","PercentagePoints"=>"%",_=>""};
            string description;
            if(part is EveryNthCycleBonus cyclePart){
                var clauses=new List<string>();if(cyclePart.DamageBonusRatio>0)clauses.Add("피해 +"+Text(row,"DamageBonusPercent")+"%");if(cyclePart.ChargeTimeMultiplier<1)clauses.Add("충전시간 -"+Text(row,"ChargeReductionPercent")+"%");
                description="매 "+Text(row,"Every")+"번째 기본 [자폭드론] "+string.Join(", ",clauses)+" (선택지 추가 자폭 제외)";
            }else description=label+" +"+Text(row,"Value")+suffix;
            if(Text(row,"BonusId")=="")definition.Description+=(definition.Description.Length>0?", ":"")+description;
        }
        foreach(var pair in result)foreach(var definition in pair.Value){var ordered=counts[pair.Key+"/"+definition.Level];int i=0;foreach(var part in ordered){if(part.Key!=i++)throw new FormatException("PartIndex gap");definition.Parts.Add(part.Value);}new UnitLevelBonusController(new[]{definition},definition.Level);}
        return result;
    }
    public static Dictionary<string,Presentation> ParsePresentations(JsonData rows)
    {
        rows=UnitBonusTableV2.Expand(rows);
        var result=new Dictionary<string,Presentation>();
        foreach(JsonData row in rows)if(Text(row,"RecordType")=="Description"){
            string key=Text(row,"UnitKey"),text=Text(row,"Description"),link=Text(row,"EffectLink");int level=Integer(row,"Level");
            bool validLink = link=="None" || link=="ChiefAttackSpeed"&&key=="AlphanChief" || link=="HackingProduction"&&key=="UnitData_Deltan" || link=="HackingConsumption"&&key=="UnitData_Gamman";
            if(string.IsNullOrWhiteSpace(key)||level<1||string.IsNullOrWhiteSpace(text)||text.Contains("<")||text.Contains(">")||!validLink)throw new FormatException("Bonus description");
            result.Add(key+"/"+level,new Presentation {Text=text,EffectLink=link,HighlightNumbers=Boolean(row,"HighlightNumbers"),LinkTerms=Boolean(row,"LinkTerms")});
        }
        return result;
    }
    static bool Boolean(JsonData row,string key)=>Text(row,key) switch {"true" or "True" or "1"=>true,"false" or "False" or "0"=>false,_=>throw new FormatException(key)};
}
