using System.Net;
using AQueen.App.Data;
using AQueen.App.Data.Runs;
using AQueen.Tests.TestBase;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Integration
{
    // AB#805: the web UI is served same-origin from wwwroot, and the new run
    // control endpoints are wired through the real HTTP stack. Same host setup as
    // RunsEndpointSqliteSmokeTests: production DI graph, throwaway SQLite file.
    [TestClass]
    public class WebUiSmokeTests
    {
        private const string UnknownRunId = "01HV0M5W2K7Z3PXY7ZB9C0NTR1";

        private string _dbPath;
        private WebApplicationFactory<AQueenApp.Program> _factory;
        private HttpClient _client;

        [TestInitialize]
        public void Setup()
        {
            _dbPath = Path.Combine(Path.GetTempPath(), $"aqueen-ui-smoke-{Guid.NewGuid():N}.db");

            _factory = new WebApplicationFactory<AQueenApp.Program>()
                .WithWebHostBuilder(b =>
                    b.UseSetting("ConnectionStrings:Default", $"Data Source={_dbPath}").UseTestApiToken());

            var dbFactory = _factory.Services.GetRequiredService<IDbContextFactory<AQueenContext>>();
            using (var context = dbFactory.CreateDbContext())
            {
                context.Database.Migrate();
            }

            _client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }).WithApiToken();
        }

        [TestMethod]
        public async Task GetRoot_ServesTheHtmlAppShell()
        {
            // Act
            var response = await _client.GetAsync(new Uri("/", UriKind.Relative));
            var body = await response.Content.ReadAsStringAsync();

            // Assert — the UI itself, not the old redirect to /health.
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("text/html", response.Content.Headers.ContentType?.MediaType);
            StringAssert.Contains(body, "id=\"app-shell\"");
            StringAssert.Contains(body, "app.js");
        }

        [TestMethod]
        public async Task GetRoot_ServesTheDashboardSections()
        {
            // Act
            var body = await _client.GetStringAsync(new Uri("/", UriKind.Relative));

            // Assert — AB#814: every container app.js renders into is in the shell
            // (Projects nav, task list, Now view, task detail with tabs, both dialogs). AB#836: the
            // sidebar's Recent list is gone (Recently finished on Now is the one list). AB#857: Follow
            // up, and the New task dialog's limits, uncommitted-changes and start-status lines.
            foreach (var id in new[]
            {
                "project-list", "view-list", "new-project-button", "project-form", "active-list",
                "new-task-button", "start-form", "task-project", "working-dir", "now-view", "now-cards",
                "finished-list", "detail", "pipeline", "tablist", "agents", "checks", "timeline", "changes",
                "verdict", "question-panel", "answer-form", "cancel-button", "announcer", "about", "system-model", "all-view", "all-list", "status-filters", "project-filter",
                "now-cards-waiting", "now-cards-running", "now-cards-queued", "see-all", "goal-toggle", "answer-echo",
                "working-dir-error", "project-channel-error", "conn", "all-search", "run-again-button", "archive-button",
                "follow-up-button", "again-hint", "task-limits", "task-dirty", "start-status",
            })
            {
                StringAssert.Contains(body, $"id=\"{id}\"", $"index.html is missing #{id}");
            }
        }

        [TestMethod]
        [DataRow("/app.js", "javascript")]
        [DataRow("/app.css", "text/css")]
        public async Task GetStaticAsset_IsServedWithItsContentType(string path, string mediaTypeFragment)
        {
            // Act
            var response = await _client.GetAsync(new Uri(path, UriKind.Relative));
            var body = await response.Content.ReadAsStringAsync();

            // Assert
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            StringAssert.Contains(response.Content.Headers.ContentType?.MediaType ?? string.Empty, mediaTypeFragment);
            Assert.IsTrue(body.Length > 0, $"{path} is empty");
        }

        // AB#865: the dashboard's static files revalidate on every load, so a reload after an update
        // fetches the new file, and an unchanged one comes back as a 304.
        [TestMethod]
        [DataRow("/app.js")]
        [DataRow("/app.css")]
        public async Task GetStaticAsset_RevalidatesOnEveryLoad(string path)
        {
            // Arrange
            var first = await _client.GetAsync(new Uri(path, UriKind.Relative));
            var etag = first.Headers.ETag;
            using var conditional = new HttpRequestMessage(HttpMethod.Get, new Uri(path, UriKind.Relative));
            if (etag is not null)
            {
                conditional.Headers.IfNoneMatch.Add(etag);
            }

            // Act
            var revalidated = await _client.SendAsync(conditional);

            // Assert
            Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
            Assert.IsTrue(first.Headers.CacheControl?.NoCache == true, $"{path} must carry Cache-Control: no-cache, got '{first.Headers.CacheControl}'");
            Assert.IsNotNull(etag, $"{path} must carry an ETag to revalidate against");
            Assert.AreEqual(HttpStatusCode.NotModified, revalidated.StatusCode);
            Assert.IsTrue(revalidated.Headers.CacheControl?.NoCache == true, $"the 304 for {path} must keep Cache-Control: no-cache");
        }

        // AB#865: the page carrying the API token stays no-store (AB#862), not the static files' no-cache.
        [TestMethod]
        [DataRow("/")]
        [DataRow("/index.html")]
        public async Task GetIndex_StaysNoStore(string path)
        {
            // Act
            var response = await _client.GetAsync(new Uri(path, UriKind.Relative));

            // Assert
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.IsTrue(response.Headers.CacheControl?.NoStore == true, $"{path} must stay no-store");
            Assert.IsFalse(response.Headers.CacheControl?.NoCache == true, $"{path} must not pick up the static files' no-cache");
        }

        // ADR-0023: PUT replaces the project, so the project dialog must carry the risk hint
        // or every dashboard edit would clear it.
        [TestMethod]
        public async Task ProjectDialog_CarriesTheRiskHint()
        {
            // Act
            var body = await _client.GetStringAsync(new Uri("/", UriKind.Relative));
            var script = await _client.GetStringAsync(new Uri("/app.js", UriKind.Relative));

            // Assert
            StringAssert.Contains(body, "<select id=\"project-risk\"");
            foreach (var value in new[] { "", "low", "medium", "high" })
            {
                StringAssert.Contains(body, $"<option value=\"{value}\"", $"the risk hint select is missing \"{value}\"");
            }
            StringAssert.Contains(script, "$('project-risk').value = editing && own(RISK_HINTS, projectEditing.defaultRiskHint)");
            StringAssert.Contains(script, "defaultRiskHint: own(RISK_HINTS, riskHint) ? riskHint : null");
        }

        // AB#868: a failed check shows the reason its result carries, under the check.
        [TestMethod]
        public async Task GetAppJs_ChecksCardShowsAFailedChecksReason()
        {
            // Act
            var script = await _client.GetStringAsync(new Uri("/app.js", UriKind.Relative));

            // Assert
            StringAssert.Contains(script, "(results || []).forEach((c) => { if (c.reason) reasons.set(c.criterionId, String(c.reason)); });");
            StringAssert.Contains(script, "const reason = result === 'fail' ? reasons.get(c.id) || '' : '';");
            StringAssert.Contains(script, "reason ? h('div', { class: 'k check-reason' }, reason) : null");
        }

        // ADR-0025: the New task dialog asks "What kind of task?" only while the server has feature
        // tasks on, sends the choice as the run's kind, and the task page names the kind.
        [TestMethod]
        public async Task TaskDialog_OffersTheTaskKind_OnlyWhenFeatureTasksAreOn()
        {
            // Act
            var body = await _client.GetStringAsync(new Uri("/", UriKind.Relative));
            var script = await _client.GetStringAsync(new Uri("/app.js", UriKind.Relative));

            // Assert
            StringAssert.Contains(body, "<fieldset id=\"task-kind\" class=\"pick task-kind spaced\" hidden>");
            StringAssert.Contains(body, "<legend>What kind of task?</legend>");
            StringAssert.Contains(body, "<input type=\"radio\" name=\"kind\" value=\"fix-bug\" checked>");
            StringAssert.Contains(body, "<input type=\"radio\" name=\"kind\" value=\"add-feature\">");
            StringAssert.Contains(body, "<input type=\"radio\" name=\"kind\" value=\"clean-up-code\">");
            StringAssert.Contains(script, "'clean-up-code': 'Clean up code'");
            StringAssert.Contains(script, "return Boolean(app.limits && app.limits.featureTasksEnabled === true);");
            StringAssert.Contains(script, "setHidden($('task-kind'), !featureTasksOn());");
            StringAssert.Contains(script, "if (featureTasksOn()) request.kind = selectedKind();");
            StringAssert.Contains(script, "own(TASK_KINDS, run.kind) ? ['Kind of task', own(TASK_KINDS, run.kind)] : null,");
        }

        // AB#884: a start refused for having no test project shows the server's reason by the kind
        // choice, and editing the kind or the folder clears it.
        [TestMethod]
        public async Task TaskDialog_ShowsTheNoTestProjectReason_ByTheKindChoice()
        {
            // Act
            var body = await _client.GetStringAsync(new Uri("/", UriKind.Relative));
            var script = await _client.GetStringAsync(new Uri("/app.js", UriKind.Relative));

            // Assert
            var kindChoice = body.IndexOf("<fieldset id=\"task-kind\"", StringComparison.Ordinal);
            var kindError = body.IndexOf("<p id=\"task-kind-error\" class=\"field-error\" hidden></p>", StringComparison.Ordinal);
            Assert.IsTrue(kindChoice >= 0 && kindError > kindChoice && kindError < body.IndexOf("</fieldset>", kindChoice, StringComparison.Ordinal), "the reason sits inside the kind choice");
            StringAssert.Contains(script, "} else if (err.code === 'ERRRUN028' && !$('task-kind').hidden) {");
            StringAssert.Contains(script, "showError($('task-kind-error'), capitalize(err.message));");
            StringAssert.Contains(script, "if (event.target === $('working-dir') || event.target.name === 'kind') showError($('task-kind-error'), '');");
        }

        // AB#829: a folder that is not a .NET project is the folder's fault: the reason sits by the folder field.
        [TestMethod]
        public async Task TaskDialog_ShowsTheNotDotNetReason_ByTheFolder()
        {
            // Act
            var script = await _client.GetStringAsync(new Uri("/app.js", UriKind.Relative));

            // Assert
            StringAssert.Contains(script, "if (code === 'ERRRUN031') return { field: 'folder', text: message };");
        }

        [TestMethod]
        [DataRow("judged: 'Judged by the reviewer'")]
        [DataRow("if (checkKind === 'judged') return { glyph: 'dash', text: kind, cls: 'faint', kind: '' };")]
        [DataRow("clarify_timeout: \"you didn't answer its question in time\"")]
        [DataRow("clarify_undeliverable: \"its question couldn't be sent to you\"")]
        public async Task GetAppJs_NamesEveryServerCodeInPlainWords(string mapping)
        {
            // Act
            var script = await _client.GetStringAsync(new Uri("/app.js", UriKind.Relative));

            // Assert — AB#859 / AB#866: the prose-only check kind and both clarify stop reasons.
            StringAssert.Contains(script, mapping);
        }

        // AB#905: every compile refusal code in the closed catalogue has a plain sentence and a next
        // step in app.js, and neither repeats the code or the compiler's own words.
        [TestMethod]
        public async Task GetAppJs_NamesEveryCompileRefusalCodeInPlainWords()
        {
            // Act
            var script = await _client.GetStringAsync(new Uri("/app.js", UriKind.Relative));

            // Assert
            string[] jargon = ["_", "governance", "criterion", "criteria", "filter", "FullyQualifiedName", "contract", "compile", "draft", "known test"];
            foreach (var code in Enum.GetValues<AQueen.Types.Enums.CompileRefusalCode>())
            {
                var wire = AQueen.App.Engine.Exceptions.ContractRefusedException.WireName(code);
                var entry = System.Text.RegularExpressions.Regex.Match(script,
                    $@"^  {wire}: \{{ why: (?<q>['""])(?<why>.+?)\k<q>,\s+(?:more: (?<m>['""])(?<more>.+?)\k<m>,\s+)?fix: (?<f>['""])(?<fix>.+?)\k<f> \}},\r?$",
                    System.Text.RegularExpressions.RegexOptions.Multiline);
                Assert.IsTrue(entry.Success, $"COMPILE_REFUSALS has no plain sentence and next step for {wire}");
                foreach (var text in new[] { entry.Groups["why"].Value, entry.Groups["more"].Value, entry.Groups["fix"].Value })
                {
                    foreach (var word in jargon)
                    {
                        Assert.IsFalse(text.Contains(word, StringComparison.OrdinalIgnoreCase), $"{wire}: '{text}' uses '{word}'");
                    }
                }
            }
            StringAssert.Contains(script, "governance_weakening: { why: \"AQueen couldn't find a check that proves this task is done.\",");
            StringAssert.Contains(script, "more: 'A check that passes before any work starts proves nothing.',");
        }

        // AB#905: a refused compile reads as the plain sentence, keeps the recorded reason behind
        // "Details", lists what AQueen proposed, and makes editing the goal the main action.
        [TestMethod]
        public async Task GetAppJs_CompileRefusal_ShowsPlainCopy_DetailsAndEditGoalAsTheMainAction()
        {
            // Act
            var script = await _client.GetStringAsync(new Uri("/app.js", UriKind.Relative));
            var html = await _client.GetStringAsync(new Uri("/", UriKind.Relative));

            // Assert
            StringAssert.Contains(script, "return run.error ? compileRefusalCopy(state) || failedCopy(run.error) : failedOutcomeCopy(state);");
            StringAssert.Contains(script, "proposed: proposedChecks(state.proposed), raw: state.run.error, rawLabel: 'Details' },");
            StringAssert.Contains(script, "h('summary', {}, box.rawLabel || 'Full error text')");
            StringAssert.Contains(script, "h('p', { class: 'lbl' }, 'What AQueen proposed')");
            StringAssert.Contains(script, "runAgain: copy.retry ? 'primary' : code === 'draft_invalid' ? 'secondary' : null,");
            StringAssert.Contains(script, "setHidden($('edit-goal-button'), !copy || !copy.editGoal);");
            StringAssert.Contains(script, "$('edit-goal-button').addEventListener('click', () => { if (detail && detail.run) openTaskDialog(detail.run, false, true); });");
            StringAssert.Contains(script, "setText($('task-dialog-title'), taskFollows ? 'Follow up' : run && !editGoal ? 'Run again' : 'New task');");
            StringAssert.Contains(script, "if (key === 'contract' && value.refused) { state.proposed = value; state.contractTries = LATE_ARTIFACT_ATTEMPTS; }");
            StringAssert.Contains(script, "if (status === 200 && data && !data.refused) app.contractById.set(run.runId, data);");
            StringAssert.Contains(html, "id=\"edit-goal-button\" class=\"btn btn-primary\" data-icon-before=\"edit\"");
            StringAssert.Contains(html, ">Edit goal and start again</button>");
        }

        // AB#905: a compile question that could not be sent is shown under "couldn't be sent", with
        // the way to answer it.
        [TestMethod]
        public async Task GetAppJs_UndeliveredQuestion_IsShownWithItsNextStep()
        {
            // Act
            var script = await _client.GetStringAsync(new Uri("/app.js", UriKind.Relative));

            // Assert
            StringAssert.Contains(script, "if (run.error === 'clarify_undeliverable' && run.undeliveredQuestion) {");
            StringAssert.Contains(script, "question: String(run.undeliveredQuestion), fix: 'Edit the goal to answer it, then start again.' } };");
            StringAssert.Contains(script, "box.question ? h('blockquote', { class: 'question' }, box.question) : null,");
        }

        // AB#862: one fetch wrapper (api()) sends the API token, so every API call carries it.
        [TestMethod]
        public async Task GetAppJs_SendsTheApiTokenThroughItsOneFetchCall()
        {
            // Act
            var script = await _client.GetStringAsync(new Uri("/app.js", UriKind.Relative));

            // Assert
            Assert.AreEqual(1, System.Text.RegularExpressions.Regex.Count(script, @"\bfetch\("), "app.js must call fetch only inside api()");
            Assert.IsFalse(script.Contains("XMLHttpRequest", StringComparison.Ordinal), "app.js must not bypass api()");
            Assert.IsFalse(script.Contains("EventSource", StringComparison.Ordinal), "app.js must not bypass api()");
            StringAssert.Contains(script, "document.querySelector('meta[name=\"aqueen-api-token\"]')");
            StringAssert.Contains(script, "Authorization: `Bearer ${API_TOKEN}`");
        }

        [TestMethod]
        public async Task GetAppJs_NeverRendersThroughInnerHtml()
        {
            // Act
            var script = await _client.GetStringAsync(new Uri("/app.js", UriKind.Relative));

            // Assert — the UI's XSS discipline: server text only via textContent / DOM APIs.
            Assert.IsFalse(script.Contains("innerHTML", StringComparison.Ordinal), "app.js must not use innerHTML");
            Assert.IsFalse(script.Contains("insertAdjacentHTML", StringComparison.Ordinal), "app.js must not use insertAdjacentHTML");
            Assert.IsFalse(script.Contains("outerHTML", StringComparison.Ordinal), "app.js must not use outerHTML");
            Assert.IsFalse(script.Contains("document.write", StringComparison.Ordinal), "app.js must not use document.write");
            Assert.IsFalse(script.Contains("DOMParser", StringComparison.Ordinal), "app.js must not use DOMParser");
            Assert.IsFalse(script.Contains("srcdoc", StringComparison.Ordinal), "app.js must not use srcdoc");
            Assert.IsFalse(script.Contains("createContextualFragment", StringComparison.Ordinal), "app.js must not use createContextualFragment");
            Assert.IsFalse(script.Contains("setHTMLUnsafe", StringComparison.Ordinal), "app.js must not use setHTMLUnsafe");
            Assert.IsFalse(script.Contains("parseHTMLUnsafe", StringComparison.Ordinal), "app.js must not use parseHTMLUnsafe");
            Assert.IsFalse(
                System.Text.RegularExpressions.Regex.IsMatch(script, @"setAttribute\(\s*['""](href|src)['""]\s*,\s*[^'""\s]"),
                "app.js must not set href/src from a non-literal value via setAttribute");
        }

        [TestMethod]
        public async Task GetAppJs_BuildsEveryHrefWithHashFor()
        {
            // Act
            var script = await _client.GetStringAsync(new Uri("/app.js", UriKind.Relative));

            // Assert — AB#814: links only point inside the app (hash routes built by
            // hashFor), so a future `href: data.url` cannot slip in.
            Assert.IsFalse(
                System.Text.RegularExpressions.Regex.IsMatch(script, @"setAttr\([^;]*?'href',(?>\s*)(?!hashFor\()"),
                "setAttr(…, 'href', …) must use hashFor(…)");
            Assert.IsFalse(
                System.Text.RegularExpressions.Regex.IsMatch(script, @"\bhref:(?>\s*)(?!hashFor\()"),
                "h(…, { href: … }) must use hashFor(…)");
            Assert.IsFalse(
                System.Text.RegularExpressions.Regex.IsMatch(script, @"\.(href|src)\s*=[^=]"),
                "app.js must not assign .href / .src directly");
        }

        [TestMethod]
        [DataRow("/")]
        [DataRow("/app.js")]
        [DataRow("/api/runs")]
        public async Task Responses_CarryTheSecurityHeaders(string path)
        {
            // Act
            var response = await _client.GetAsync(new Uri(path, UriKind.Relative));

            // Assert — AB#814: no framing, no foreign script, no sniffing, no referrer.
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual(
                "default-src 'self'; img-src 'self' data:; object-src 'none'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'",
                string.Join(",", response.Headers.GetValues("Content-Security-Policy")));
            Assert.AreEqual("DENY", string.Join(",", response.Headers.GetValues("X-Frame-Options")));
            Assert.AreEqual("nosniff", string.Join(",", response.Headers.GetValues("X-Content-Type-Options")));
            Assert.AreEqual("no-referrer", string.Join(",", response.Headers.GetValues("Referrer-Policy")));
        }

        [TestMethod]
        public async Task GetHealth_StillServed()
        {
            // Act
            var response = await _client.GetAsync(new Uri("/health", UriKind.Relative));

            // Assert
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        }

        // AB#875: only a feature run asks for its proof, through api() (getOnce), and Verify shows
        // its plain evidence line under the checks.
        [TestMethod]
        public async Task GetAppJs_FeatureRunShowsItsProofEvidence_ThroughApi()
        {
            // Act
            var script = await _client.GetStringAsync(new Uri("/app.js", UriKind.Relative));
            var html = await _client.GetStringAsync(new Uri("/", UriKind.Relative));

            // Assert
            StringAssert.Contains(script, "if (isFeatureRun(state.run) && (coreWanted || proofPending(state))) wants.proof = getOnce(runPath(id, '/proof'));");
            StringAssert.Contains(script, "(each failed before your change and passes now, covering your change)");
            StringAssert.Contains(script, "built, tests pass, red half unavailable: ");
            StringAssert.Contains(html, "id=\"verify-evidence\"");
        }

        [TestMethod]
        public async Task GetProof_UnknownRun_Returns404()
        {
            // Act
            var response = await _client.GetAsync(new Uri($"/api/runs/{UnknownRunId}/proof", UriKind.Relative));

            // Assert
            Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        }

        [TestMethod]
        public async Task PostAnswer_UnknownRun_Returns404()
        {
            // Arrange
            using var content = JsonBody("{\"answer\":\"staging\"}");

            // Act
            var response = await _client.PostAsync(
                new Uri($"/api/runs/{UnknownRunId}/answer", UriKind.Relative), content);

            // Assert
            Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        }

        [TestMethod]
        public async Task PostCancel_UnknownRun_Returns404()
        {
            // Act
            var response = await _client.PostAsync(new Uri($"/api/runs/{UnknownRunId}/cancel", UriKind.Relative), null);

            // Assert
            Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        }

        [TestMethod]
        public async Task GetRun_NotAwaitingInput_OmitsPendingQuestion()
        {
            // Arrange — seed a run directly; nothing is parked on the awaiter for it.
            var runId = _factory.Services.GetRequiredService<IRunIndex>().Register("ui goal", "wd").RunId;

            // Act
            var response = await _client.GetAsync(new Uri($"/api/runs/{runId}", UriKind.Relative));
            var body = await response.Content.ReadAsStringAsync();

            // Assert
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.IsFalse(body.Contains("pendingQuestion", StringComparison.OrdinalIgnoreCase), body);
            Assert.IsFalse(body.Contains("undeliveredQuestion", StringComparison.OrdinalIgnoreCase), body);
        }

        private static StringContent JsonBody(string json)
            => new(json, System.Text.Encoding.UTF8, "application/json");

        [TestCleanup]
        public void Cleanup()
        {
            _client?.Dispose();
            _factory?.Dispose();

            SqliteConnection.ClearAllPools();
            try
            {
                if (_dbPath is not null && File.Exists(_dbPath))
                {
                    File.Delete(_dbPath);
                }
            }
            catch (IOException)
            {
                // Best-effort cleanup; a leaked temp db file is harmless.
            }
        }
    }
}
