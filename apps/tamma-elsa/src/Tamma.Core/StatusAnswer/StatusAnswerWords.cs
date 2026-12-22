using System.Text.RegularExpressions;
using Tamma.Core.Redaction;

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
        ["sre"] = ("the reliability engineer", "مهندس الموثوقية"),
        ["reviewer"] = ("the reviewer", "المراجِع"),
        ["researcher"] = ("the researcher", "الباحث"),
        ["dba"] = ("the database administrator", "مدير قواعد البيانات"),
        ["support"] = ("the support agent", "موظف الدعم"),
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

    /// <summary>What an event type is about, in Arabic: the longest start of the type that is listed counts.</summary>
    private static readonly Dictionary<string, string> EventsArabic = new(StringComparer.Ordinal)
    {
        ["ACCEPTANCE"] = "التحقق من القبول",
        ["ACCEPTANCE_CRITERIA"] = "معايير القبول",
        ["ACCEPTANCE_RULES"] = "قواعد القبول",
        ["ACCESS"] = "مراجعة الصلاحيات",
        ["ACTION"] = "التحقق من إجراء",
        ["ADL"] = "دورة العمل الآلية",
        ["ADR"] = "قرار التصميم",
        ["AGENT"] = "الوكيل",
        ["AGENT.DISPATCH"] = "إرسال العمل إلى وكيل",
        ["AGENT_CONFIG"] = "إعدادات الوكيل",
        ["AGENT_DISPATCH"] = "إرسال العمل إلى وكيل",
        ["AGENT_RUN"] = "تشغيل الوكيل",
        ["ALERT"] = "التنبيه",
        ["AMBIGUITY"] = "فحص الغموض",
        ["ANALYTICS"] = "الإحصاءات",
        ["API_KEY"] = "مفتاح الواجهة البرمجية",
        ["APPROVAL"] = "الموافقة",
        ["AUDIT"] = "سجل التدقيق",
        ["BACKLOG"] = "ترتيب قائمة الأعمال",
        ["BILLING"] = "الفوترة",
        ["BLOCKER"] = "معالجة العائق",
        ["BRAIN"] = "خطوة سير العمل",
        ["BRANCH"] = "الفرع",
        ["BRANCH.CLEANUP"] = "تنظيف الفروع",
        ["BRANCH.CONFLICT"] = "تعارض الفرع",
        ["BRANCH.SYNC"] = "مزامنة الفرع",
        ["BUDGET"] = "الميزانية",
        ["CI"] = "الفحوص الآلية",
        ["CI.HEALTH"] = "فحص سلامة الفحوص الآلية",
        ["CI_SECRET"] = "أسرار الفحوص الآلية",
        ["CLARIFY"] = "الأسئلة التوضيحية",
        ["CODE"] = "الشيفرة",
        ["CODE_REVIEW"] = "مراجعة الشيفرة",
        ["CODE_REVIEW.PR_CREATED"] = "إنشاء طلب الدمج",
        ["CODE_REVIEW.MERGED"] = "دمج طلب الدمج",
        ["COMMIT"] = "حفظ التغييرات في Git",
        ["CONTEXT"] = "جمع السياق",
        ["CONVENTION"] = "قواعد الكتابة",
        ["CYCLE"] = "دورة المهمة",
        ["DATA"] = "تصدير البيانات",
        ["DB"] = "العمل على قاعدة البيانات",
        ["DB.MIGRATION"] = "ترحيل قاعدة البيانات",
        ["DB.BACKUP"] = "النسخة الاحتياطية لقاعدة البيانات",
        ["DEBUG"] = "تصحيح الخطأ",
        ["DECISION"] = "القرار",
        ["DECOMPOSITION"] = "تقسيم المهام",
        ["DEPLOY"] = "النشر",
        ["DEPLOY.ROLLBACK"] = "التراجع عن النشر",
        ["DEPS"] = "تحديث الاعتماديات",
        ["DESIGN"] = "التصميم",
        ["DIFF_REVIEW"] = "مراجعة التغييرات",
        ["DOCS"] = "التوثيق",
        ["DOCUMENT"] = "المستند",
        ["EMAIL"] = "البريد الإلكتروني",
        ["ENTITLEMENT"] = "حدود الخطة",
        ["ESCALATION"] = "الإحالة إلى شخص",
        ["EXPLORATORY"] = "الاختبار الاستكشافي",
        ["EXPORT"] = "التصدير",
        ["FOLLOW_UP"] = "تشغيل المتابعة",
        ["GATE"] = "فحص الجودة",
        ["GDPR"] = "طلب البيانات الشخصية",
        ["GIT"] = "عملية Git",
        ["GIT.BRANCH_CREATED"] = "إنشاء الفرع",
        ["GIT.BRANCH_DELETED"] = "حذف الفرع",
        ["GIT.BRANCH_SYNC"] = "مزامنة الفرع",
        ["GIT.COMMIT"] = "حفظ التغييرات في Git",
        ["GIT.PUSH"] = "دفع التغييرات",
        ["GIT.PR_OPENED"] = "فتح طلب الدمج",
        ["GIT.PR_REOPENED"] = "إعادة فتح طلب الدمج",
        ["GIT.PR_CLOSED"] = "إغلاق طلب الدمج",
        ["GIT.PR_MERGE"] = "دمج طلب الدمج",
        ["GIT.PR_COMMENTED"] = "التعليق على طلب الدمج",
        ["GIT.PR_REVIEW_COMMENTED"] = "التعليق على طلب الدمج",
        ["GIT.ISSUE_UPDATED"] = "تحديث المهمة",
        ["GIT.RELEASE_CREATED"] = "إنشاء الإصدار",
        ["GIT.PR_CREATED"] = "إنشاء طلب الدمج",
        ["GIT.PR_MERGED"] = "دمج طلب الدمج",
        ["GUIDANCE"] = "الإرشادات",
        ["HOSTING"] = "الاستضافة",
        ["IMPERSONATION"] = "الدخول نيابة عن مستخدم",
        ["INCIDENT"] = "معالجة الحادث",
        ["INSTALLATION"] = "ربط المنصة",
        ["INSTALLATION_REPOSITORIES"] = "مستودعات المنصة",
        ["INTEGRATION_CREDENTIAL"] = "بيانات الربط",
        ["ISSUE"] = "المهمة",
        ["ISSUES"] = "إنشاء المهام",
        ["ISSUE_STATUS"] = "حالة المهمة",
        ["ITERATION"] = "السبرنت",
        ["JIRA"] = "تذكرة Jira",
        ["KNOWN_ISSUE"] = "المشكلة المعروفة",
        ["LAWH"] = "لوحة القرارات",
        ["LLM"] = "طلب النموذج",
        ["LOG"] = "سجلات التشغيل",
        ["MERGE"] = "دمج التغييرات",
        ["MERGE_APPROVAL"] = "الموافقة على الدمج",
        ["NOTIFICATION"] = "الإشعار",
        ["OBS"] = "إعداد المراقبة",
        ["ONBOARDING"] = "الإعداد الأول",
        ["ORCHESTRATOR"] = "المنسّق",
        ["ORCHESTRATOR.DECISION"] = "قرار المنسّق",
        ["ORCHESTRATOR.WORKFLOW"] = "بدء سير العمل",
        ["PLAN"] = "الخطة",
        ["PLAN_APPROVAL"] = "الموافقة على الخطة",
        ["PLATFORM"] = "منصة Git",
        ["PR"] = "طلب الدمج",
        ["PRICING"] = "الأسعار",
        ["PROJECT"] = "المشروع",
        ["PROMPT"] = "نص التعليمات",
        ["PROVIDER"] = "مزوّد النماذج",
        ["PROVIDER_CHAIN"] = "ترتيب المزوّدين",
        ["PROVIDER_KEY"] = "مفتاح المزوّد",
        ["RELEASE"] = "الإصدار",
        ["REPO"] = "المستودع",
        ["RESEARCH"] = "البحث",
        ["REVIEW"] = "المراجعة",
        ["REVIEW_FEEDBACK"] = "ملاحظات المراجعة",
        ["REVIEW_GATES"] = "فحوص المراجعة",
        ["ROUTE"] = "توجيه المهمة",
        ["SCHEDULE"] = "التشغيل المجدول",
        ["SECRET"] = "السر المحفوظ",
        ["SECRETS"] = "الأسرار المحفوظة",
        ["SECURITY"] = "فحص الأمان",
        ["SHELL"] = "جلسة الأوامر",
        ["SPLIT_PARENT"] = "المهمة الأصلية",
        ["STANDUP"] = "الملخص اليومي",
        ["TDD"] = "حفظ التغييرات في Git",
        ["TDD_DEBUG"] = "تصحيح الاختبارات",
        ["TEAM"] = "الفريق",
        ["TECH_DEBT"] = "الدين التقني",
        ["TENANT"] = "المؤسسة",
        ["TEST"] = "الاختبارات",
        ["TEST_PLAN"] = "خطة الاختبار",
        ["THREAT_MODEL"] = "نموذج التهديدات",
        ["TOOL"] = "استخدام أداة",
        ["TOOL_LOOP"] = "عمل الوكيل",
        ["TRACKER"] = "متابعة المهام",
        ["TRIAGE"] = "فرز المهام",
        ["USER"] = "حساب المستخدم",
        ["USER_DATA"] = "بيانات المستخدم",
        ["WORKFLOW"] = "سير العمل",
        ["WORKITEM"] = "عنصر العمل",
    };

    /// <summary>What was done to it, put before the name.</summary>
    private static readonly Dictionary<string, string> EventActionsArabic = new(StringComparer.Ordinal)
    {
        ["CREATED"] = "إنشاء",
        ["CREATE"] = "إنشاء",
        ["UPDATED"] = "تحديث",
        ["CHANGED"] = "تغيير",
        ["DELETED"] = "حذف",
        ["REMOVED"] = "حذف",
        ["CLOSED"] = "إغلاق",
        ["GENERATED"] = "توليد",
        ["REFACTORED"] = "إعادة هيكلة",
        ["MERGED"] = "دمج",
        ["LINKED"] = "ربط",
        ["ASSIGNED"] = "إسناد",
        ["MOVED"] = "نقل",
        ["ARCHIVED"] = "أرشفة",
        ["REGISTERED"] = "تسجيل",
        ["ACTIVATED"] = "تفعيل",
        ["DEACTIVATED"] = "إيقاف",
        ["WRITTEN"] = "كتابة",
        ["PRODUCED"] = "إعداد",
        ["ROTATED"] = "تدوير",
        ["ROTATE"] = "تدوير",
        ["SENT"] = "إرسال",
        ["TAGGED"] = "وسم",
        ["RESET"] = "إعادة ضبط",
    };

    /// <summary>The fields whose stored values are codes to say in words.</summary>
    private static readonly HashSet<string> CodeFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "status", "state", "role", "type", "kind", "documentType", "taskType", "issueType",
        "assignedRole", "producedByRole", "requiredRole", "reviewerRole",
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
        // Redacted first: a credential whose separators became spaces is no longer recognized.
        var safe = CredentialRedactor.RedactKeepLines(name) ?? string.Empty;
        if (safe != (name ?? string.Empty)) return safe;
        var words = WordBreaks().Split(safe.Trim()).Where(w => w.Length > 0)
            .Select(w => w.Length > 1 && w.All(char.IsUpper) && w.Length < 4 ? w : w.ToLowerInvariant()).ToList();
        if (words.Count == 0) return string.Empty;
        var text = string.Join(' ', words);
        return char.ToUpperInvariant(text[0]) + text[1..];
    }

    /// <summary>Text of a record: a bare code such as <c>max-iterations-reached</c> as words, anything else unchanged.</summary>
    public static string Text(string text) => Code().IsMatch(text.Trim()) && !text.Any(char.IsDigit) ? Name(text) : text;

    /// <summary>
    /// The value of a stored field: a state, role or type in words, anything else (a branch, a file, a
    /// variable) exactly as stored.
    /// </summary>
    public static string Field(string? name, string value)
    {
        if (name is null || !CodeFields.Contains(name.Replace("_", string.Empty).Replace("-", string.Empty))) return value;
        return name.ToLowerInvariant() is "status" or "state" && States.ContainsKey(value) ? State(value, arabic: false) : Text(value);
    }

    /// <summary><c>CODE.GENERATED.SUCCESS</c> → "Code generated"; in Arabic, what it was about: "توليد الشيفرة".</summary>
    public static string EventName(string type, bool arabic = false)
    {
        if (arabic) return EventNameArabic(type.ToUpperInvariant().Split('.')) ?? $"«{EventName(type)}»";
        var parts = type.Split('.', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (parts.Count > 1 && parts[^1].ToUpperInvariant() is "SUCCESS" or "SUCCEEDED") parts.RemoveAt(parts.Count - 1);
        return Name(string.Join('.', parts).ToLowerInvariant());
    }

    private static string? EventNameArabic(string[] parts)
    {
        if (parts.Length > 1 && EventsArabic.TryGetValue($"{parts[0]}.{parts[1]}", out var exact)) return exact;
        if (!EventsArabic.TryGetValue(parts[0], out var about)) return null;
        return parts.Length > 1 && EventActionsArabic.TryGetValue(parts[1], out var action) ? $"{action} {about}" : about;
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
