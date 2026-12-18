namespace AgentSandbox.Tests;

public sealed class SandboxSourceTests
{
	[Fact]
	public void A_source_repo_dir_makes_a_clone_of_it() =>
		SandboxSource.FromInspect("""{"workspace": "/w/app", "source_repo_dir": "/w/app/"}""")
			.Should().Be(SandboxSource.CloneOf("/w/app"));

	[Fact]
	public void Reads_a_clone_from_the_full_output_of_sbx_0_54() =>
		SandboxSource.FromInspect("""
			{
			  "id": "9d89f201-a850-4253-8558-88e95932937c",
			  "name": "app",
			  "agent": "claude",
			  "kits": ["docker.io/sbx/claude@sha256:86f0", "/Users/owner/.local/share/agent-sandbox/kits/0.2.0/markeli-agent-claude"],
			  "state": "running",
			  "created_version": "v0.54.0",
			  "workspace": "/Users/owner/src/app",
			  "source_repo_dir": "/Users/owner/src/app",
			  "secrets": [{"name": "github", "source": "command"}],
			  "runtime_mounts": [],
			  "host_mounts": [{"container_target": "/run/sandbox/source", "host_path": "/Users/owner/src/app", "read_only": true}],
			  "working_dir": "",
			  "effective_working_dir": "/Users/owner/src/app"
			}
			""").Should().Be(SandboxSource.CloneOf("/Users/owner/src/app"));

	[Theory]
	[InlineData("""{"workspace": "/w/dir"}""")]
	[InlineData("""{"workspace": "/w/dir", "source_repo_dir": null}""")]
	public void Only_a_workspace_is_a_direct_mount(string json) =>
		SandboxSource.FromInspect(json).Should().Be(SandboxSource.Direct("/w/dir"));

	[Fact]
	public void Reads_a_sandbox_without_a_workspace_from_the_full_output_of_sbx_0_56() =>
		SandboxSource.FromInspect("""
			{
			  "id": "e7de6492-ae8e-4f89-b99b-e20af6a5aef8",
			  "name": "tmp",
			  "agent": "claude",
			  "kits": ["docker.io/sbx/claude@sha256:aab6"],
			  "state": "running",
			  "created_version": "v0.56.0",
			  "secrets": [],
			  "runtime_mounts": [],
			  "host_mounts": [
			    {
			      "container_target": "/home/agent/.claude/skills",
			      "host_path": "/Users/owner/Library/Application Support/com.docker.sandboxes/sandboxes/agent-skills",
			      "read_only": true
			    }
			  ],
			  "working_dir": "",
			  "effective_working_dir": "/home/agent/workspace"
			}
			""").Should().Be(SandboxSource.None);

	[Theory]
	[InlineData("""{"host_mounts": []}""")]
	[InlineData("""{"workspace": null, "host_mounts": []}""")]
	[InlineData("""{"workspace": "", "host_mounts": [{"container_target": "/home/agent/.claude/skills"}]}""")]
	public void No_workspace_and_no_clone_mount_is_a_sandbox_without_a_workspace(string json) =>
		SandboxSource.FromInspect(json).Should().Be(SandboxSource.None);

	[Theory]
	[InlineData("""{"host_mounts": [{"container_target": "/run/sandbox/source", "host_path": "/w/app"}]}""")]
	[InlineData("""{"source_repo_dir": "/w/app", "host_mounts": []}""")]
	[InlineData("""{"workspace": "", "host_mounts": {}}""")]
	public void No_workspace_but_signs_of_a_clone_is_unknown(string json) =>
		SandboxSource.FromInspect(json).Should().BeNull();

	[Theory]
	[InlineData("")]
	[InlineData("not json")]
	[InlineData("""[{"workspace": "/w/dir"}]""")]
	[InlineData("""{"name": "app"}""")]
	[InlineData("""{"workspace": ""}""")]
	[InlineData("""{"workspace": 1}""")]
	[InlineData("""{"workspace": "/w/dir", "source_repo_dir": ""}""")]
	[InlineData("""{"workspace": "/w/dir", "source_repo_dir": true}""")]
	public void Anything_else_is_unknown(string json) =>
		SandboxSource.FromInspect(json).Should().BeNull();
}
