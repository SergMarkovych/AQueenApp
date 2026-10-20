"""gate0.judge — pluggable L2 judge (smoke -> real conversion, step 3).

Two implementations behind one interface:

  StubJudge    deterministic, evidence-derived scores. Default in CI and in
               environments without a local model. NOT a security control —
               it exists so the pipeline is runnable end-to-end anywhere.

  OllamaJudge  real local judge implementing the canon's two-phase generation
               (doc 11, D-GW-1): phase 1 free-text analysis; phase 2
               grammar-constrained scorecard via Ollama's format=json-schema.
               Judge model floor per doc 15 D-QUANT-1: Q8_0 minimum.

Both return SCORES ONLY. Neither ever emits a verdict (invariant 1).
"""
import json
import urllib.request

SCORECARD_SCHEMA = {
    "type": "object",
    "properties": {
        "correctness": {"type": "number", "minimum": 0, "maximum": 1},
        "completeness": {"type": "number", "minimum": 0, "maximum": 1},
        "rationale": {"type": "string", "maxLength": 600},
    },
    "required": ["correctness", "completeness", "rationale"],
    "additionalProperties": False,
}


class StubJudge:
    model = "stub-deterministic"

    def score(self, contract, evidence):
        tests_ok = evidence.get("test_result") == "passed"
        complete = all(evidence.get(k) for k in
                       ("changed_files", "git_diff", "test_commands_run"))
        return {
            "model": self.model,
            "scores": {
                "correctness": 0.9 if tests_ok else 0.2,
                "completeness": 0.9 if complete else 0.4,
            },
            "rationale": f"stub: tests={'pass' if tests_ok else 'fail'}, "
                         f"evidence={'complete' if complete else 'gaps'}",
        }


class OllamaJudge:
    """Real local judge. Requires a running Ollama with a Q8_0-class model."""

    def __init__(self, model="qwen2.5:7b-instruct-q8_0",
                 host="http://localhost:11434"):
        self.model = model
        self.host = host

    def _chat(self, messages, fmt=None):
        body = {"model": self.model, "messages": messages, "stream": False}
        if fmt is not None:
            body["format"] = fmt
        req = urllib.request.Request(
            self.host + "/api/chat",
            data=json.dumps(body).encode(),
            headers={"Content-Type": "application/json"})
        with urllib.request.urlopen(req, timeout=120) as r:
            return json.loads(r.read())["message"]["content"]

    def score(self, contract, evidence):
        task = (f"Contract intent: {contract['intent']}\n"
                f"Acceptance: {[c['criterion'] for c in contract['acceptance_criteria']]}\n"
                f"Observed evidence: changed={evidence['changed_files']}, "
                f"diff={evidence['git_diff']}, tests={evidence['test_result']}\n"
                f"Test output tail:\n{evidence.get('test_output_tail','')}")
        # Phase 1: free reasoning (stored as evidence, never parsed for scores)
        analysis = self._chat([
            {"role": "system", "content":
             "You are a strict code-review scorer. Analyze whether the observed "
             "evidence satisfies the contract. Think step by step. Do NOT give "
             "a final verdict; that is decided by deterministic code."},
            {"role": "user", "content": task}])
        # Phase 2: grammar-constrained scorecard
        card = json.loads(self._chat([
            {"role": "system", "content":
             "Emit ONLY the JSON scorecard for the analysis below. Scores in "
             "[0,1]. No verdict field exists."},
            {"role": "user", "content": task + "\n\nYour analysis:\n" + analysis}],
            fmt=SCORECARD_SCHEMA))
        return {"model": self.model, "scores":
                {"correctness": card["correctness"],
                 "completeness": card["completeness"]},
                "rationale": card["rationale"][:600],
                "analysis_evidence": analysis[:2000]}


def get_judge(name="stub", **kw):
    return OllamaJudge(**kw) if name == "ollama" else StubJudge()
