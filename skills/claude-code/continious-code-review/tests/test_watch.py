"""Tests of watch.py against a faked glab API and a faked model; run: python3 -m unittest discover -s tests."""
import argparse
import fcntl
import json
from pathlib import Path
import re
import shutil
import sys
import tempfile
import unittest
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parent.parent / "scripts"))
import watch  # noqa: E402

ME = "markeli-reviewer"
BASE, START = "b" * 40, "c" * 40
HEAD_A, HEAD_B = "a" * 40, "d" * 40
ENDPOINT = "projects/1/merge_requests/7"


def mr(head, reviewers=(ME,)):
    return {"iid": 7, "project_id": 1, "state": "opened", "draft": False, "sha": head, "title": "T", "description": "",
            "web_url": "https://gitlab.com/g/p/-/merge_requests/7", "reviewers": [{"username": r} for r in reviewers],
            "assignees": [], "diff_refs": {"base_sha": BASE, "start_sha": START, "head_sha": head}}


def thread(resolved=False, author=ME):
    return {"id": "t1", "notes": [{"author": {"username": author}, "system": False, "resolvable": True,
                                   "resolved": resolved,
                                   "body": "**[P1] x**\n\n<!-- continuous-code-review:finding:r:0 -->"}]}


class FakeGitLab:
    """Answers glab api calls from the MR and its discussions, and records what is written."""

    def __init__(self, request):
        self.request = request
        self.threads = []
        self.writes = []
        self.approved_by = []
        self.fail_unapprove = False
        self.fail_approve = False

    def run(self, *args, cwd=None, input_text=None, timeout=90, output=None):
        if args[0] != "glab":
            raise AssertionError(f"unexpected command: {args}")
        method, path = args[args.index("--method") + 1], args[args.index("--method") + 2]
        if method != "GET":
            self.writes.append((method, path, json.loads(input_text) if input_text else None))
            if path.endswith("/unapprove") and self.fail_unapprove:
                raise RuntimeError("glab завершился с кодом 1")
            if path.endswith("/approve") and self.fail_approve:
                raise RuntimeError("glab завершился с кодом 1")
            return "{}"
        if path == f"{ENDPOINT}/approvals":
            return json.dumps({"approved_by": [{"user": {"username": u}} for u in self.approved_by]})
        if path == "user":
            return json.dumps({"username": ME})
        if path.startswith("merge_requests?"):
            requested = ME in [r["username"] for r in self.request["reviewers"]]
            listed = [self.request] if f"reviewer_username={ME}" in path and requested else []
            return "\n".join(json.dumps(m) for m in listed)
        if path == ENDPOINT:
            return json.dumps(self.request)
        if path.startswith(f"{ENDPOINT}/discussions"):
            return "\n".join(json.dumps(t) for t in self.threads)
        if path == "projects/1":
            return json.dumps({"ssh_url_to_repo": "git@gitlab.com:g/p.git"})
        raise AssertionError(f"unexpected request: {method} {path}")


class OnceTests(unittest.TestCase):
    def setUp(self):
        self.directory = Path(tempfile.mkdtemp())
        self.addCleanup(shutil.rmtree, self.directory, ignore_errors=True)
        self.gitlab = FakeGitLab(mr(HEAD_A))
        self.reviews = []
        patches = [mock.patch.object(watch, "run", self.gitlab.run),
                   mock.patch.object(watch, "review_snapshot", self.review)]
        for patch in patches:
            patch.start()
            self.addCleanup(patch.stop)
        self.findings = []
        self.checks = []

    def review(self, remote, request, refs, discussions, model, before_model):
        before_model()
        self.reviews.append(request["sha"])
        return {"summary": "", "documents": [], "findings": list(self.findings), "threads": list(self.checks)}

    def watcher(self):
        args = argparse.Namespace(action="run", platform="gitlab", user=None, role="reviewer", model="opus",
                                  publish=True, output=self.directory, once=True, all_projects=True, host="gitlab.com",
                                  approve=True, author=[], label=None, label_by=None)
        return watch.Watcher(args)

    def approvals(self):
        return [(method, path, data) for method, path, data in self.gitlab.writes if path.endswith("approve")]

    def test_reviews_an_mr_of_any_project_without_a_checkout_and_approves_a_clean_head(self):
        self.assertEqual(self.watcher().once(), 0)

        self.assertEqual(self.reviews, [HEAD_A])
        self.assertEqual(self.approvals(), [("POST", f"{ENDPOINT}/approve", {"sha": HEAD_A})])
        self.assertTrue((self.directory / "1" / "7" / "approved.json").exists())

    def test_does_not_approve_a_head_with_findings(self):
        self.findings = [{"priority": "P1", "title": "Bug", "path": "a.py", "line": 1, "body": "x", "inline": False}]

        self.watcher().once()

        self.assertEqual(self.approvals(), [])
        self.assertTrue(any(path.endswith("/discussions") for _, path, _ in self.gitlab.writes))

    def test_does_not_approve_twice_or_review_again_the_same_head(self):
        self.watcher().once()
        self.watcher().once()

        self.assertEqual(self.reviews, [HEAD_A])
        self.assertEqual(len(self.approvals()), 1)

    def test_withdraws_the_approval_of_an_older_head_before_anything_else(self):
        self.watcher().once()
        self.gitlab.request = mr(HEAD_B)
        self.review = mock.Mock(side_effect=RuntimeError("model unavailable"))

        with mock.patch.object(watch, "review_snapshot", self.review):
            self.assertEqual(self.watcher().once(), 1)

        self.assertEqual(self.approvals()[-1], ("POST", f"{ENDPOINT}/unapprove", {}))
        self.assertFalse((self.directory / "1" / "7" / "approved.json").exists())

    def test_approves_the_stored_review_once_the_owner_resolves_the_open_thread_without_a_model_call(self):
        self.gitlab.threads = [thread()]
        self.watcher().once()
        self.assertEqual(self.approvals(), [])

        self.gitlab.threads = [thread(resolved=True)]
        self.watcher().once()

        self.assertEqual(self.reviews, [HEAD_A])
        self.assertEqual(self.approvals(), [("POST", f"{ENDPOINT}/approve", {"sha": HEAD_A})])

    def test_rechecks_its_thread_but_does_not_approve_after_the_request_is_withdrawn(self):
        self.gitlab.threads = [thread()]
        (self.directory / "1" / "7").mkdir(parents=True)
        (self.directory / "1" / "7" / "tracking").touch()
        self.gitlab.request = mr(HEAD_A, reviewers=())
        self.checks = [{"id": "t1", "status": "fixed", "evidence": "fixed in a.py"}]

        self.watcher().once()

        self.assertEqual(self.reviews, [HEAD_A])
        self.assertIn(("PUT", f"{ENDPOINT}/discussions/t1", {"resolved": True}), self.gitlab.writes)
        self.assertEqual(self.approvals(), [])

    def test_keeps_visiting_an_approved_mr_after_the_request_is_withdrawn_and_withdraws_on_a_new_head(self):
        self.watcher().once()
        self.gitlab.request = mr(HEAD_B, reviewers=())

        self.watcher().once()

        self.assertEqual(self.approvals()[-1], ("POST", f"{ENDPOINT}/unapprove", {}))
        self.assertEqual(self.reviews, [HEAD_A])

    def test_keeps_the_record_and_fails_the_pass_when_the_approval_cannot_be_withdrawn(self):
        self.watcher().once()
        self.gitlab.request = mr(HEAD_B)
        self.gitlab.fail_unapprove = True
        self.gitlab.approved_by = [ME]

        self.assertEqual(self.watcher().once(), 1)

        self.assertTrue((self.directory / "1" / "7" / "approved.json").exists())

    def test_forgets_an_approval_that_is_already_gone(self):
        self.watcher().once()
        self.gitlab.request = mr(HEAD_B, reviewers=())
        self.gitlab.fail_unapprove = True

        self.assertEqual(self.watcher().once(), 0)

        self.assertFalse((self.directory / "1" / "7" / "approved.json").exists())

    def test_stops_visiting_a_merged_mr(self):
        self.watcher().once()
        self.gitlab.request = dict(mr(HEAD_A), state="merged")

        self.watcher().once()

        self.assertEqual(self.watcher().tracked(), set())

    def test_withdraws_on_a_new_head_of_a_closed_and_reopened_mr(self):
        self.watcher().once()
        self.gitlab.request = dict(mr(HEAD_A, reviewers=()), state="closed")
        self.watcher().once()
        self.assertEqual(self.watcher().tracked(), {(1, 7)})

        self.gitlab.request = mr(HEAD_B, reviewers=())
        self.watcher().once()

        self.assertEqual(self.approvals()[-1], ("POST", f"{ENDPOINT}/unapprove", {}))

    def test_a_stop_left_by_an_earlier_pass_does_not_stop_this_one(self):
        watcher = self.watcher()
        watcher.directory.mkdir(parents=True, exist_ok=True)
        watcher.stopping.touch()

        self.assertEqual(watcher.once(), 0)

        self.assertEqual(self.reviews, [HEAD_A])

    def test_withdraws_stale_approvals_before_reviewing_anything(self):
        self.watcher().once()
        self.gitlab.request = mr(HEAD_B)
        order = []
        self.gitlab.writes = order

        def review(*args, **kwargs):
            order.append(("REVIEW", "", None))
            return self.review(*args, **kwargs)

        with mock.patch.object(watch, "review_snapshot", review):
            self.watcher().once()

        self.assertEqual(order[0], ("POST", f"{ENDPOINT}/unapprove", {}))
        self.assertIn(("REVIEW", "", None), order)

    def test_does_not_retry_an_approval_gitlab_refused_for_the_same_head(self):
        self.gitlab.fail_approve = True

        self.assertEqual(self.watcher().once(), 0)
        self.watcher().once()

        self.assertEqual(len(self.approvals()), 1)
        self.assertFalse((self.directory / "1" / "7" / "approved.json").exists())

    def test_records_an_approval_that_went_through_although_the_call_failed(self):
        self.gitlab.fail_approve = True
        self.gitlab.approved_by = [ME]

        self.watcher().once()

        self.assertTrue((self.directory / "1" / "7" / "approved.json").exists())

    def test_withdraws_without_the_approve_flag(self):
        self.watcher().once()
        self.gitlab.request = mr(HEAD_B)
        watcher = self.watcher()
        watcher.args.approve = False

        watcher.once()

        self.assertIn(("POST", f"{ENDPOINT}/unapprove", {}), self.gitlab.writes)

    def test_exits_0_at_once_while_another_pass_holds_the_lock(self):
        watcher = self.watcher()
        watcher.directory.mkdir(parents=True, exist_ok=True)
        with watcher.lock_path.open("a+") as lock:
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
            self.assertEqual(watcher.once(), 0)

        self.assertEqual(self.reviews, [])

    def test_does_not_approve_without_the_flag(self):
        watcher = self.watcher()
        watcher.args.approve = False

        watcher.once()

        self.assertEqual(self.approvals(), [])



BOT = "markeli-reviewer[bot]"
AGENT, OWNER = "markeli-agent", "Markeli"


def pull(number, head=HEAD_A, author=AGENT, labels=(), draft=False, state="open", merged=False):
    return {"number": number, "state": state, "merged": merged, "draft": draft, "title": f"PR {number}", "body": "",
            "html_url": f"https://github.com/o/r/pull/{number}", "user": {"login": author},
            "labels": [{"name": label} for label in labels], "head": {"sha": head}, "base": {"sha": START}}


def labeled(actor, label="agent-review"):
    return {"event": "labeled", "label": {"name": label}, "actor": {"login": actor}}


class FakeGitHub:
    """Answers gh api calls from repositories, their PRs, label events, reviews and threads; records writes."""

    def __init__(self):
        self.repositories = {10: {"id": 10, "full_name": "o/a", "ssh_url": "git@github.com:o/a.git"},
                             20: {"id": 20, "full_name": "o/b", "ssh_url": "git@github.com:o/b.git"}}
        self.pulls = {(10, 1): pull(1)}
        self.events = {}
        self.reviews = {}
        self.threads = {}
        self.writes = []
        self.fail_dismiss = False
        self.fail_resolve = False
        self.on_approve = lambda: None
        self.comments = {}

    def key(self, full_name, number):
        return next(i for i, r in self.repositories.items() if r["full_name"] == full_name), int(number)

    def run(self, *args, cwd=None, input_text=None, timeout=90, output=None):
        if args[:2] != ("gh", "api"):
            raise AssertionError(f"unexpected command: {args}")
        if args[2] == "graphql":
            return self.graphql(args)
        method, path = args[args.index("--method") + 1], args[args.index("--method") + 2]
        data = json.loads(input_text) if input_text else None
        lines = "\n".join
        if path.startswith("installation/repositories"):
            return lines(json.dumps(r) for r in self.repositories.values())
        if match := re.fullmatch(r"repositories/(\d+)", path):
            return json.dumps(self.repositories[int(match[1])])
        match = re.fullmatch(r"repos/(\w+/\w+)/(pulls|issues|compare)(?:/([^?]+))?(?:\?.*)?", path)
        full_name, kind, rest = match.groups()
        if kind == "pulls" and rest is None:
            return lines(json.dumps(p) for (repo, _), p in self.pulls.items()
                         if self.repositories[repo]["full_name"] == full_name and p["state"] == "open")
        if kind == "compare":
            return json.dumps({"merge_base_commit": {"sha": BASE}})
        number, _, tail = rest.partition("/")
        key = self.key(full_name, number)
        if method != "GET":
            self.writes.append((method, f"{kind}/{tail}" if tail else kind, data))
        if kind == "issues" and tail.startswith("events"):
            return lines(json.dumps(e) for e in self.events.get(key, []))
        if kind == "issues" and tail.startswith("comments"):
            comments = self.comments.setdefault(key, [])
            if method == "GET":
                return lines(json.dumps(c) for c in comments)
            comments.append({"id": len(comments) + 1, "user": {"login": BOT}, "body": data["body"],
                             "html_url": f"https://github.com/{full_name}/pull/{number}#issuecomment-{len(comments) + 1}"})
            return "{}"
        if tail == "":
            return json.dumps(self.pulls[key])
        if tail.startswith("comments"):
            return "{}"
        reviews = self.reviews.setdefault(key, [])
        if tail.startswith("reviews") and method == "GET":
            return lines(json.dumps(r) for r in reviews)
        if tail == "reviews":
            state = {"APPROVE": "APPROVED", "COMMENT": "COMMENTED"}[data["event"]]
            reviews.append({"id": len(reviews) + 1, "user": {"login": BOT}, "state": state,
                            "commit_id": data["commit_id"]})
            if state == "APPROVED":
                self.on_approve()
            return "{}"
        if match := re.fullmatch(r"reviews/(\d+)/dismissals", tail):
            if self.fail_dismiss:
                raise RuntimeError("gh завершился с кодом 1")
            reviews[int(match[1]) - 1]["state"] = "DISMISSED"
            return "{}"
        raise AssertionError(f"unexpected request: {method} {path}")

    def graphql(self, args):
        fields = dict(arg.split("=", 1) for arg in args if "=" in arg and not arg.startswith("--"))
        query = fields["query"]
        if "reviewThreads" in query:
            key = self.key(f"{fields['owner']}/{fields['name']}", fields["number"])
            return "\n".join(json.dumps(t) for t in self.threads.get(key, []))
        self.writes.append(("GRAPHQL", re.search(r"\{\s*(\w+)\(", query)[1], fields["thread"]))
        if "resolveReviewThread" in query and self.fail_resolve:
            raise RuntimeError("gh завершился с кодом 1")
        return "{}"


def review_thread(resolved=False):
    # GraphQL names an App without its [bot] suffix
    return {"id": "PRRT_1", "isResolved": resolved, "comments": {"nodes": [{
        "body": "**[P1] x**\n\n<!-- continuous-code-review:finding:r:0 -->", "path": "a.py", "line": 1,
        "author": {"login": "markeli-reviewer", "__typename": "Bot"}}]}}


class GitHubTests(unittest.TestCase):
    def setUp(self):
        self.directory = Path(tempfile.mkdtemp())
        self.addCleanup(shutil.rmtree, self.directory, ignore_errors=True)
        self.github = FakeGitHub()
        self.reviews = []
        self.findings = []
        self.checks = []
        for patch in [mock.patch.object(watch, "run", self.github.run),
                      mock.patch.object(watch, "review_snapshot", self.review)]:
            patch.start()
            self.addCleanup(patch.stop)

    def review(self, remote, request, refs, discussions, model, before_model):
        before_model()
        self.reviews.append((remote, request["iid"], request["sha"]))
        return {"summary": "", "documents": [], "findings": list(self.findings), "threads": list(self.checks)}

    def watcher(self):
        args = argparse.Namespace(action="run", platform="github", user=BOT, role="both", model="opus", publish=True,
                                  output=self.directory, once=True, all_projects=True, host=None, approve=True,
                                  author=[AGENT], label="agent-review", label_by=OWNER)
        return watch.Watcher(args)

    def test_reviews_the_agents_prs_and_those_the_owner_labelled_across_repositories(self):
        self.github.pulls = {
            (10, 1): pull(1),
            (10, 2): pull(2, author=AGENT, draft=True),
            (20, 3): pull(3, author=OWNER, labels=["agent-review"]),
            (20, 4): pull(4, author=OWNER, labels=["agent-review"]),
            (20, 5): pull(5, author=OWNER),
            (20, 6): pull(6, author=OWNER, labels=["agent-review"]),
        }
        self.github.events = {(20, 3): [labeled(OWNER)], (20, 4): [labeled(AGENT)],
                              (20, 6): [labeled(OWNER), labeled(AGENT)]}

        self.assertEqual(self.watcher().once(), 0)

        self.assertEqual(self.reviews, [("git@github.com:o/a.git", 1, HEAD_A), ("git@github.com:o/b.git", 3, HEAD_A)])

    def test_does_not_approve_when_someone_else_sets_the_label_again_during_the_review(self):
        self.github.pulls = {(20, 3): pull(3, author=OWNER, labels=["agent-review"])}
        self.github.events = {(20, 3): [labeled(OWNER)]}

        def review(*args, **kwargs):
            self.github.events[(20, 3)].append(labeled(AGENT))
            return self.review(*args, **kwargs)

        with mock.patch.object(watch, "review_snapshot", review):
            self.watcher().once()

        self.assertEqual(len(self.reviews), 1)
        self.assertNotIn((20, 3), self.github.reviews)

    def test_approves_the_reviewed_head(self):
        self.watcher().once()

        self.assertEqual(self.github.reviews[(10, 1)][0]["state"], "APPROVED")
        self.assertEqual(self.github.reviews[(10, 1)][0]["commit_id"], HEAD_A)
        self.assertTrue((self.directory / "10" / "1" / "approved.json").exists())

    def test_dismisses_its_approval_of_an_older_head_before_reviewing_the_new_one(self):
        self.watcher().once()
        self.github.pulls[(10, 1)] = pull(1, head=HEAD_B)
        order = self.github.writes = []

        def review(*args, **kwargs):
            order.append(("REVIEW", "", None))
            return self.review(*args, **kwargs)

        with mock.patch.object(watch, "review_snapshot", review):
            self.watcher().once()

        self.assertEqual(order[0][:2], ("PUT", "pulls/reviews/1/dismissals"))
        self.assertEqual(self.github.reviews[(10, 1)][0]["state"], "DISMISSED")
        self.assertEqual(self.github.reviews[(10, 1)][1]["commit_id"], HEAD_B)

    def test_says_once_that_the_approval_does_not_cover_a_new_head_and_retries_the_refused_dismissal(self):
        self.watcher().once()
        self.github.pulls[(10, 1)] = pull(1, head=HEAD_B, author=OWNER)
        self.github.fail_dismiss = True

        self.assertEqual(self.watcher().once(), 0)
        self.watcher().once()

        comments = [r for r in self.github.reviews[(10, 1)] if r["state"] == "COMMENTED"]
        self.assertEqual([r["commit_id"] for r in comments], [HEAD_B])
        self.assertTrue((self.directory / "10" / "1" / "approved.json").exists())

        self.github.fail_dismiss = False
        self.watcher().once()

        self.assertEqual(self.github.reviews[(10, 1)][0]["state"], "DISMISSED")
        self.assertFalse((self.directory / "10" / "1" / "approved.json").exists())

    def test_withdraws_at_once_an_approval_given_while_a_new_head_was_pushed(self):
        self.github.on_approve = lambda: self.github.pulls.update({(10, 1): pull(1, head=HEAD_B)})

        self.watcher().once()

        self.assertEqual(self.github.reviews[(10, 1)][0]["state"], "DISMISSED")
        self.assertFalse((self.directory / "10" / "1" / "approved.json").exists())

    def test_comments_a_finding_on_its_line_on_its_file_or_on_the_pr(self):
        finding = {"priority": "P1", "title": "Bug", "path": "a.py", "line": 3, "body": "x"}
        self.findings = [dict(finding, inline=True, changed=True), dict(finding, inline=False, changed=True),
                         dict(finding, inline=False, changed=False)]

        self.watcher().once()

        comments = [(path, data) for method, path, data in self.github.writes if path.endswith("comments")]
        self.assertEqual([path for path, _ in comments], ["pulls/comments", "pulls/comments", "issues/comments"])
        self.assertEqual({k: comments[0][1][k] for k in ("path", "line", "side", "commit_id")},
                         {"path": "a.py", "line": 3, "side": "RIGHT", "commit_id": HEAD_A})
        self.assertEqual(comments[1][1]["subject_type"], "file")
        self.assertIn("Файл `a.py:3`", comments[2][1]["body"])
        self.assertFalse((self.directory / "10" / "1" / "approved.json").exists())

    def test_replies_in_its_own_thread_and_approves_once_the_owner_resolves_what_it_could_not(self):
        self.github.threads[(10, 1)] = [review_thread()]
        self.github.fail_resolve = True
        self.checks = [{"id": "PRRT_1", "status": "fixed", "evidence": "fixed in a.py"}]

        self.assertEqual(self.watcher().once(), 0)

        self.assertIn(("GRAPHQL", "addPullRequestReviewThreadReply", "PRRT_1"), self.github.writes)
        self.assertIn(("GRAPHQL", "resolveReviewThread", "PRRT_1"), self.github.writes)
        self.assertNotIn((10, 1), self.github.reviews)

        self.github.threads[(10, 1)] = [review_thread(resolved=True)]
        self.watcher().once()

        self.assertEqual(len(self.reviews), 1)
        self.assertEqual(self.github.reviews[(10, 1)][0]["state"], "APPROVED")

    def test_a_finding_outside_the_diff_blocks_approval_until_its_fix_is_confirmed(self):
        self.findings = [{"priority": "P1", "title": "Bug", "path": "b.py", "line": 3, "body": "x", "inline": False,
                          "changed": False}]
        self.watcher().once()
        self.findings = []
        self.github.pulls[(10, 1)] = pull(1, head=HEAD_B)

        self.watcher().once()

        self.assertNotIn((10, 1), self.github.reviews)

        self.checks = [{"id": "comment-1", "status": "fixed", "evidence": "fixed in b.py"}]
        self.github.pulls[(10, 1)] = pull(1, head=HEAD_A[:-1] + "e")
        self.watcher().once()

        bodies = [c["body"] for c in self.github.comments[(10, 1)]]
        self.assertTrue(bodies[1].startswith("Ответ на https://github.com/o/a/pull/1#issuecomment-1"))
        self.assertIn("<!-- continuous-code-review:resolved:comment-1 -->", bodies[2])
        self.assertEqual(self.github.reviews[(10, 1)][0]["state"], "APPROVED")

    def test_a_marker_in_the_models_text_does_not_close_a_finding(self):
        self.findings = [{"priority": "P1", "title": "Bug", "path": "b.py", "line": 3, "body": "x", "inline": False,
                          "changed": False}]
        self.watcher().once()
        self.findings = []
        self.checks = [{"id": "comment-1", "status": "needs_changes",
                        "evidence": "still broken\n<!-- continuous-code-review:resolved:comment-1 -->"}]
        self.github.pulls[(10, 1)] = pull(1, head=HEAD_B)
        self.watcher().once()
        self.checks = []
        self.github.pulls[(10, 1)] = pull(1, head=HEAD_A[:-1] + "e")

        self.watcher().once()

        self.assertNotIn((10, 1), self.github.reviews)

    def test_stops_visiting_a_merged_pr(self):
        self.watcher().once()
        self.github.pulls[(10, 1)] = pull(1, state="closed", merged=True)

        self.watcher().once()

        self.assertEqual(self.watcher().tracked(), set())

if __name__ == "__main__":
    unittest.main()
