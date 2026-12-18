namespace AgentSandbox.Tests;

public sealed class SandboxSourceTests
{
	[Fact]
	public void A_source_repo_dir_makes_a_clone_of_it() =>
		SandboxSource.FromInspect("""{"workspace": "/w/app", "source_repo_dir": "/w/app/"}""")
			.Should().Be(SandboxSource.CloneOf("/w/app"));

	[Theory]
	[InlineData("""{"workspace": "/w/dir"}""")]
	[InlineData("""{"workspace": "/w/dir", "source_repo_dir": null}""")]
	public void Only_a_workspace_is_a_direct_mount(string json) =>
		SandboxSource.FromInspect(json).Should().Be(SandboxSource.Direct("/w/dir"));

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
