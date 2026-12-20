using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.StatusAnswer;

namespace Tamma.Core.Tests.StatusAnswer;

/// <summary>
/// D15-26 — port of Desktop's <c>status_answer.rs</c> routing tests (flow-selection rule),
/// including the reviewer, round-3, round-4 and round-5 probes. A wrong route (a coding
/// question answered from project records) costs more than a miss, so every "must not route"
/// probe is as load-bearing as the "must route" ones.
/// </summary>
[TestFixture]
public sealed class StatusQuestionRouterTests
{
    private static void AssertRoutes(IEnumerable<string> questions)
    {
        foreach (var q in questions)
            StatusQuestionRouter.IsStatusQuestion(q).Should().BeTrue("expected status question: {0}", q);
    }

    private static void AssertDoesNotRoute(IEnumerable<string> questions)
    {
        foreach (var q in questions)
            StatusQuestionRouter.IsStatusQuestion(q).Should().BeFalse("expected non-status: {0}", q);
    }

    [Test]
    public void Flow_selection_matches_status_questions_and_ignores_code_requests()
    {
        AssertRoutes(new[]
        {
            "Is D15 done?",
            "What's waiting on me?",
            "Did we decide model-routing?",
            "Why did the run stop?",
            "What is the status of PR #855?",
            "Where are we on Epic D14?",
            "Have we decided flow-catalog?",
        });
        AssertDoesNotRoute(new[]
        {
            "Fix the login redirect bug",
            "Implement canonical model identity",
            "Refactor the right pane component",
            "Work on issue #42",
            "Add a unit test for reconcile",
        });
    }

    [Test]
    public void Requests_and_code_questions_that_mention_status_are_not_status_questions()
    {
        AssertDoesNotRoute(new[]
        {
            "Make the project status panel collapsible",
            "Change the status of the badge to green",
            "Show what's next in the sidebar",
            "What is the status code returned by foo()?",
            "Is this function complete?",
            "Are the unit tests running in CI on every push?",
            "Can you rename 'project status' to 'Overview'?",
            "The overview pane shows the project status twice and the subway map overlaps the tree when the window is narrow, and I want to refactor it so that each section owns its own scroll area",
        });
        AssertRoutes(new[]
        {
            "Is CI green?",
            "How's D15 going?",
            "Why did the run fail?",
            "Did the build finish?",
            "Where is the PR for D14 at?",
            "Is it done?",
            "Is anything running?",
            "ما حالة D15؟",
            "ما التالي في المشروع؟",
            "What’s waiting on me?",
        });
    }

    [Test]
    public void Reviewer_routing_probes()
    {
        AssertRoutes(new[]
        {
            "Is the build green?",
            "Where are we?",
            "Any updates?",
            "Which tasks are blocked?",
            "Who is the PR waiting on?",
            "Did the agent finish?",
            "What happened to the run?",
            "What are the agents doing?",
            "What's next?",
            "What's next for D15?",
            "What's done so far?",
            "What is running now?",
            "Is the PR merged into the release branch?",
            "Has D15 been merged yet?",
            "Is D15 still waiting?",
            "ما حالة المشروع؟",
            "هل تم دمج الطلب؟",
            "ماذا بعد في المشروع؟",
            "أين وصلنا؟",
        });
        AssertDoesNotRoute(new[]
        {
            "What is running on port 8080?",
            "What's next.js?",
            "What's done by git rebase?",
            "Is the workflow engine running on a separate thread?",
            "Is it done in rust?",
            "Why did the build fail on windows only, and can you fix it",
            "Why did the run fail? Please fix it",
            "هل تمتلك ذاكرة؟",
            "هل تمانع؟",
            "ماذا بعد؟ أريد أن أضيف ميزة",
            "هل تم؟",
            "Look up run 1 for me.",
            "Tell me about the plan.",
        });
    }

    [Test]
    public void Round3_routing_probes()
    {
        AssertRoutes(new[]
        {
            "What's the status please?",
            "Any updates please?",
            "ما الحالة من فضلك؟",
            "Is it done?",
            "Did it finish?",
            "What happened to the run?",
            "Is the review red?",
            "Is the deploy green?",
            "Is the build complete?",
            "How's D15 going?",
            "How is the plan going?",
            "Where is the PR for D14 at?",
            "What is the status of PR #855?",
            "Is anything running?",
            "Why did it fail?",
            "Who is waiting on me?",
            "What's blocked for D15?",
            "ما حالة المشروع؟",
            "ما التالي في المشروع؟",
            "ما حالة D15؟",
        });
        AssertDoesNotRoute(new[]
        {
            // "it" only as the whole subject.
            "Is it possible to make the test pass?",
            "Is there a way to make it fail?",
            "What does it do when the request is blocked?",
            "Is it possible to get this done?",
            "Which test does it fail?",
            "What is it doing?",
            "Is it done by design?",
            // Direct phrases need an end or the work.
            "Is anything running on port 8080?",
            "Why did it fail to compile in rust?",
            "Why did it stop at line 40 in gdb?",
            "What's waiting on the mutex in this code?",
            "Who is waiting on this future?",
            "What's blocked in tokio when I call block_on?",
            "What is the status of async fn in traits?",
            "What's the status quo here?",
            "Where is the config file at?",
            "Where is the login button at?",
            "How's the parser going to handle utf-8?",
            // Compound nouns are not the work.
            "What happened to the run button?",
            "Is the review button red?",
            "Is the deploy button green?",
            "Is the build script complete?",
            "Is the run command complete?",
            // "please" with a request.
            "What's the status? Please fix it",
            // Arabic imperatives and code nouns.
            "اكتب دالة تعيد ما حالة المستخدم",
            "اشرح لي ما حالة المتغير",
            "احذف الملف ثم ما الحالة؟",
            "غير لون الزر. ما الحالة؟",
            "غيّر لون الزر. ما الحالة؟",
            "ما التالي في تسلسل فيبوناتشي؟",
            "ما حالة المتغير في الدالة؟",
            "ما التالي؟",
        });
    }

    [Test]
    public void Round4_routing_probes()
    {
        AssertRoutes(new[]
        {
            "What's the status of the project?",
            "is the project done?",
            "how is the project going?",
            "any blockers?",
            "what's pending?",
            "what's left?",
            "what needs my attention?",
            "are we done?",
            "status?",
            "what's new?",
            "Is the pull request merged?",
            "Did we decide model-routing?",
            "Did we decide on flow-catalog?",
            "Is ISSUE-7 done?",
            "Is D15-26 done?",
            "ما التالي للمشروع؟",
            "ما الحالة؟",
            "ما الحالة من فضلك؟",
            "هل انتهى المشروع؟",
            "أين وصلنا في المشروع؟",
            "ما حالة D15؟",
            "هل تم دمج الطلب؟",
        });
        AssertDoesNotRoute(new[]
        {
            // Arabic phrases need the end, fillers or the work after them.
            "ما هي الحالة الاجتماعية؟",
            "ما الحالة الافتراضية للمكون؟",
            "ما هي الحالة الافتراضية للـ state في React؟",
            "هل انتهى التحميل؟",
            "هل انتهى الفيلم؟",
            "هل انتهى الوقت؟",
            "هل انتهت صلاحية التوكن؟",
            "ماذا ينتظر الجيل القادم؟",
            "وين وصلنا في الدرس؟",
            "أين وصلنا في الكتاب؟",
            "ما حالة الإصدار 3 من بايثون؟",
            "ما هي الحالة المطلوبة للصفحة؟",
            // English guards run before the Arabic path.
            "ما الحالة؟ can you fix it",
            "ما حالة D15؟ implement it",
            "ما الحالة؟ please add a test",
            "ما الحالة status code function()",
            "ما الحالة؟ fix the login bug",
            // Letters with digits are not ids.
            "what's running on s3?",
            "is the build green on x86?",
            "is the build done on m1?",
            "why did the build fail on s3?",
            "is anything running on k8s?",
            "who is waiting on h100?",
            "is i18n done?",
            // "request" alone, and "what's new in …".
            "is the request done?",
            "did the request fail?",
            "what is the request doing?",
            "what's new in the release?",
            "what's new in this release?",
            "what's new in the build?",
            // Decisions with a clause or a thing in a thing.
            "did we decide to use rust?",
            "did we decide on a color for the button?",
            // "broken" is not a state asked about.
            "Is the build broken?",
        });
    }

    [Test]
    public void Round5_routing_probes()
    {
        AssertRoutes(new[]
        {
            "How's D15 going?",
            "how is the project going?",
            "Is D15 merged to main?",
            "Is D15 merged into the release branch?",
            "What's waiting on me?",
            "Is D15 running?",
            "Is anything running?",
            // Bidi marks around an Arabic word do not change it.
            "ما حالة ‏المشروع‏؟",
            "ما حالة D15؟",
        });
        AssertDoesNotRoute(new[]
        {
            "how is the project going to work?",
            "how is the build going to run?",
            "how's the agent going to work?",
            "how is the agent going to plan the work?",
            "what is the build running on?",
            "what is ci running?",
            "what's the pipeline running?",
            "ما حالة الطلب؟",
            "هل انتهى الطلب؟",
        });
    }

    [Test]
    public void Bidi_isolates_embeddings_diacritics_and_tatweel_are_stripped_in_arabic()
    {
        // Isolates (LRI/RLI/PDI), embeddings (RLE/PDF), RLM/ALM-class marks and a BOM inside the words.
        AssertRoutes(new[]
        {
            "ما حالة ⁧المشروع⁩؟",
            "ما حالة ‫المشروع‬؟",
            "ما حالة ؜المشروع؟",
            "ما حالة ﻿المشروع؟",
            "ما حالة المَشروع؟",
            "ما حالة المشـــروع؟",
        });
        // Stripping never turns a request into a question.
        AssertDoesNotRoute(new[]
        {
            "اكتب‏ دالة تعيد ما حالة المستخدم",
            "غيّر لون الزر. ما الحالة؟",
        });
    }

    [Test]
    public void Saas_names_repositories_workflow_ids_and_status_requests()
    {
        AssertRoutes(new[]
        {
            "Please tell me the status",
            "Give me a status update on TAM-42",
            "Show me the status of acme/shop",
            "what's the status of acme/shop#12?",
            "Has acme/shop#12 been merged",
            "Is acme/shop PR #42 merged?",
            "Why did workflow wf-99 fail?",
            "Why is D15 blocked?",
            "who are we waiting on?",
            "What is waiting for my approval?",
            "What needs my approval?",
            "was the ADR approved?",
        });
        AssertDoesNotRoute(new[]
        {
            "Show me the status bar",
            "Give me the status update endpoint",
            "Show me the secret plan.",
            "Why is the sky red?",
            "Why did the compiler fail?",
            "What is the status of CI/CD in general?",
            "Is this function ready?",
        });
    }

    [Test]
    public void Empty_whitespace_multiline_and_long_messages_never_route()
    {
        AssertDoesNotRoute(new[] { "", "   ", "\n", "Is D15 done?\nAlso fix the bug", string.Join(' ', Enumerable.Repeat("is D15 done", 9)) });
        StatusQuestionRouter.IsStatusQuestion(null).Should().BeFalse();
    }
}
