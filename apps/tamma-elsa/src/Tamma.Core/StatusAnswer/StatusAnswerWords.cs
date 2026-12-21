using System.Text.RegularExpressions;

namespace Tamma.Core.StatusAnswer;

/// <summary>
/// The words a person reads for the codes in a record (states, roles, document types, event types),
/// in English and Arabic. The codes themselves stay in <see cref="StatusSourceRecord"/> and the API.
/// A code with no entry is shown as words: <c>needs_rework</c> becomes "Needs rework".
/// </summary>
public static partial class StatusAnswerWords
{
    private static readonly Dictionary<string, (string En, string Ar)> States = new(StringComparer.Ordinal)
    {
        ["done"] = ("Done", "مكتمل"),
        ["completed"] = ("Completed", "مكتمل"),
        ["finished"] = ("Finished", "مكتمل"),
        ["resolved"] = ("Resolved", "تم الحل"),
        ["shipped"] = ("Shipped", "تم الإصدار"),
        ["succeeded"] = ("Succeeded", "نجح"),
        ["merged"] = ("Merged", "مدموج"),
        ["closed"] = ("Closed", "مغلق"),
        ["decided"] = ("Decided", "تم اتخاذ القرار"),
        ["approved"] = ("Approved", "تمت الموافقة"),
        ["accepted"] = ("Accepted", "مقبول"),
        ["rejected"] = ("Rejected", "مرفوض"),
        ["failed"] = ("Failed", "فشل"),
        ["faulted"] = ("Failed", "فشل"),
        ["timed_out"] = ("Ran out of time", "انتهت المهلة"),
        ["stopped"] = ("Stopped", "متوقف"),
        ["terminated"] = ("Stopped", "متوقف"),
        ["cancelled"] = ("Cancelled", "ملغى"),
        ["canceled"] = ("Cancelled", "ملغى"),
        ["expired"] = ("Expired", "انتهت صلاحيته"),
        ["dismissed"] = ("Dismissed", "مستبعد"),
        ["superseded"] = ("Replaced by a newer version", "حلّت محله نسخة أحدث"),
        ["waiting"] = ("Waiting", "بالانتظار"),
        ["pending"] = ("Waiting", "بالانتظار"),
        ["suspended"] = ("Paused", "متوقف مؤقتًا"),
        ["paused"] = ("Paused", "متوقف مؤقتًا"),
        ["awaiting_approval"] = ("Waiting for approval", "بانتظار الموافقة"),
        ["awaiting_answer"] = ("Waiting for an answer", "بانتظار إجابة"),
        ["open_question"] = ("Waiting for an answer", "بانتظار إجابة"),
        ["awaiting_review"] = ("Waiting for review", "بانتظار المراجعة"),
        ["in_review"] = ("In review", "قيد المراجعة"),
        ["blocked"] = ("Blocked", "معطّل"),
        ["needs_human"] = ("Needs a person", "يحتاج إلى شخص"),
        ["escalated"] = ("Needs a person", "يحتاج إلى شخص"),
        ["running"] = ("Running", "قيد التشغيل"),
        ["working"] = ("In progress", "قيد التنفيذ"),
        ["in_progress"] = ("In progress", "قيد التنفيذ"),
        ["started"] = ("Started", "بدأ"),
        ["queued"] = ("Queued", "في قائمة الانتظار"),
        ["planned"] = ("Planned", "مخطط"),
        ["todo"] = ("To do", "لم يبدأ"),
        ["to_do"] = ("To do", "لم يبدأ"),
        ["backlog"] = ("In the backlog", "في قائمة الأعمال"),
        ["ready"] = ("Ready to start", "جاهز للبدء"),
        ["triage"] = ("Being sorted", "قيد الفرز"),
        ["open"] = ("Open", "مفتوح"),
        ["draft"] = ("Draft", "مسودة"),
        ["validated"] = ("Checked", "تم التحقق"),
        ["active"] = ("Active", "نشط"),
        ["recorded"] = ("Recorded", "مسجّل"),
        ["unknown"] = ("Unknown", "غير معروف"),
    };

    private static readonly Dictionary<string, (string En, string Ar)> People = new(StringComparer.Ordinal)
    {
        ["reviewer"] = ("the reviewer", "المراجع"),
        ["owner"] = ("the owner", "المالك"),
        ["tenant_owner"] = ("the owner", "المالك"),
        ["admin"] = ("an admin", "أحد المشرفين"),
        ["tenant_admin"] = ("an admin", "أحد المشرفين"),
        ["member"] = ("a member", "أحد الأعضاء"),
        ["user"] = ("the user", "المستخدم"),
        ["human"] = ("a person", "شخص"),
        ["a person"] = ("a person", "شخص"),
        [OutsideStep] = (OutsideStep, "إجابة أو خطوة خارج التشغيل"),
        ["developer"] = ("the developer", "المطوّر"),
        ["senior_developer"] = ("the senior developer", "المطوّر الأول"),
        ["tester"] = ("the tester", "المختبِر"),
        ["security"] = ("the security specialist", "مختص الأمن"),
        ["devops"] = ("the DevOps engineer", "مهندس العمليات"),
        ["architect"] = ("the architect", "المهندس المعماري"),
        ["product_owner"] = ("the product owner", "مالك المنتج"),
        ["tech_writer"] = ("the technical writer", "الكاتب التقني"),
        ["scrum_master"] = ("the scrum master", "قائد السكرم"),
        ["project_manager"] = ("the project manager", "مدير المشروع"),
        ["ux_designer"] = ("the UX designer", "مصمم تجربة المستخدم"),
        ["orchestrator"] = ("the orchestrator", "المنسّق"),
    };

    private static readonly Dictionary<string, (string En, string Ar)> Documents = new(StringComparer.Ordinal)
    {
        ["findings"] = ("Findings", "النتائج"),
        ["ambiguity-assessment"] = ("Open questions check", "تقييم الغموض"),
        ["clarification"] = ("Clarification", "التوضيح"),
        ["decomposition"] = ("Task breakdown", "تقسيم المهام"),
        ["plan"] = ("Plan", "الخطة"),
        ["design"] = ("Design", "التصميم"),
        ["review"] = ("Review", "المراجعة"),
        ["triage-decision"] = ("Triage decision", "قرار الفرز"),
        ["diagnosis"] = ("Diagnosis", "التشخيص"),
        ["test-spec"] = ("Test specification", "مواصفات الاختبار"),
        ["acceptance-criteria"] = ("Acceptance criteria", "معايير القبول"),
        ["backlog-ordering"] = ("Backlog order", "ترتيب الأعمال"),
        ["sprint-plan"] = ("Sprint plan", "خطة السبرنت"),
        ["test-plan"] = ("Test plan", "خطة الاختبار"),
        ["threat-model"] = ("Threat model", "نموذج التهديدات"),
        ["ux-spec"] = ("UX specification", "مواصفات تجربة المستخدم"),
        ["prose"] = ("Text", "النص"),
    };

    private static readonly Dictionary<string, (string En, string Ar)> Kinds = new(StringComparer.Ordinal)
    {
        ["epic"] = ("Epic", "ملحمة"),
        ["story"] = ("Story", "قصة"),
        ["task"] = ("Task", "مهمة"),
        ["spike"] = ("Research task", "مهمة بحث"),
        ["issue"] = ("Issue", "مشكلة"),
        ["urgent"] = ("urgent", "عاجلة"),
        ["high"] = ("high priority", "أولوية عالية"),
        ["normal"] = ("normal priority", "أولوية عادية"),
        ["low"] = ("low priority", "أولوية منخفضة"),
        ["acceptance_decision"] = ("Decision", "قرار"),
        ["approval"] = ("Approval", "موافقة"),
        ["clarification"] = ("Question", "سؤال"),
        ["review"] = ("Review", "مراجعة"),
    };

    /// <summary>What a paused run waits for when nothing names a person.</summary>
    public const string OutsideStep = "an answer or a step outside the run";

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9]*([-_][A-Za-z0-9]+)+$", RegexOptions.CultureInvariant)]
    private static partial Regex Code();

    [GeneratedRegex(@"(?<=[a-z0-9])(?=[A-Z])|[-_.\s]+", RegexOptions.CultureInvariant)]
    private static partial Regex WordBreaks();

    /// <summary><c>awaiting_review</c> → "Waiting for review".</summary>
    public static string State(string? state, bool arabic)
    {
        var key = (state ?? string.Empty).Trim().Replace(' ', '_').Replace('-', '_').ToLowerInvariant();
        return Find(States, key, arabic) ?? Name(StatusAnswerFormatter.Clean(state));
    }

    /// <summary>The state and who it waits on, without saying the same thing twice.</summary>
    public static string Status(string? state, string? waitingOn, bool arabic)
    {
        var said = State(state, arabic);
        if (string.IsNullOrWhiteSpace(waitingOn)) return said;
        var who = Who(waitingOn, arabic);
        return (state ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "awaiting_review" when waitingOn.Trim() is "reviewer" => said,
            "awaiting_review" or "awaiting_approval" or "awaiting_answer" => arabic ? $"{said} من {who}" : $"{said} from {who}",
            "waiting" or "pending" => arabic ? $"بانتظار {who}" : $"Waiting on {who}",
            _ => arabic ? $"{said}، بانتظار {who}" : $"{said}, waiting on {who}",
        };
    }

    /// <summary><c>tech_writer</c> → "the technical writer". A name stays as it is.</summary>
    public static string Who(string? who, bool arabic)
    {
        var said = StatusAnswerFormatter.Clean(who);
        return Find(People, said.ToLowerInvariant(), arabic) ?? (said.Contains('_') ? "the " + Name(said).ToLowerInvariant() : said);
    }

    /// <summary><c>test-plan</c> → "Test plan".</summary>
    public static string Document(string? type, bool arabic)
    {
        var key = (type ?? string.Empty).Trim().ToLowerInvariant();
        return Find(Documents, key, arabic) ?? (key.Length == 0 ? arabic ? "مستند" : "Document" : Name(StatusAnswerFormatter.Clean(type)));
    }

    /// <summary>The kind or priority of a work item, or the type of a task.</summary>
    public static string Kind(string? kind, bool arabic) =>
        Find(Kinds, (kind ?? string.Empty).Trim().ToLowerInvariant(), arabic) ?? Name(StatusAnswerFormatter.Clean(kind));

    /// <summary>A name made of parts, as words: <c>single-issue-cycle</c> and <c>RunTests</c> → "Single issue cycle", "Run tests".</summary>
    public static string Name(string? name)
    {
        var words = WordBreaks().Split((name ?? string.Empty).Trim()).Where(w => w.Length > 0)
            .Select(w => w.Length > 1 && w.All(char.IsUpper) && w.Length < 4 ? w : w.ToLowerInvariant()).ToList();
        if (words.Count == 0) return string.Empty;
        var text = string.Join(' ', words);
        return char.ToUpperInvariant(text[0]) + text[1..];
    }

    /// <summary>Text of a record: a bare code such as <c>max-iterations-reached</c> as words, anything else unchanged.</summary>
    public static string Text(string text) => Code().IsMatch(text.Trim()) && !text.Any(char.IsDigit) ? Name(text) : text;

    /// <summary><c>CODE.GENERATED.SUCCESS</c> → "Code generated".</summary>
    public static string EventName(string type)
    {
        var parts = type.Split('.', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (parts.Count > 1 && parts[^1].ToUpperInvariant() is "SUCCESS" or "SUCCEEDED") parts.RemoveAt(parts.Count - 1);
        return Name(string.Join('.', parts).ToLowerInvariant());
    }

    /// <summary>What a subject key is about: <c>pr:acme/shop#42</c> → "Pull request acme/shop#42".</summary>
    public static string Subject(string key, bool arabic)
    {
        var colon = key.IndexOf(':');
        if (colon <= 0) return key;
        var rest = key[(colon + 1)..];
        var repo = rest.Split(':')[0] is var first && first.Contains('/') && !first.Contains('#') ? first : null;
        string In(string en, string ar) => repo is null ? arabic ? ar : en : arabic ? $"{ar} في {repo}" : $"{en} in {repo}";
        return key[..colon] switch
        {
            "pr" => arabic ? $"طلب الدمج {rest}" : $"Pull request {rest}",
            "issue" => arabic ? $"المهمة {rest}" : $"Issue {rest}",
            "agent-run" => In("Agent run", "تشغيل وكيل"),
            "workflow" => In("Workflow run", "تشغيل"),
            "event" => arabic ? "حدث" : "Event",
            _ => key,
        };
    }

    private static string? Find(Dictionary<string, (string En, string Ar)> words, string key, bool arabic) =>
        words.TryGetValue(key, out var w) ? arabic ? w.Ar : w.En : null;
}
