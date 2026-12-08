using System;
using System.Collections.Generic;


// Reading `container inspect` as Docker and Podman print it, and listing agents through whichever runtime is installed.
public static class ContainerCliTests
{
	public static void Test(TestContext ctx)
	{
		ctx.Log("  ContainerCliTests");
		TestDockerShape(ctx);
		TestPodmanShape(ctx);
		TestNotJson(ctx);
		TestLiveList(ctx);
	}

	// Docker: a leading slash on the name, a sha256: image id, and the published port under NetworkSettings.Ports.
	private static void TestDockerShape(TestContext ctx)
	{
		string json = """
			[{"Id":"abc123","Name":"/beast_demo_1","Image":"sha256:feed","Config":{"Labels":{"beast.session":"demo_1"}},
			  "State":{"Running":true},"NetworkSettings":{"Ports":{"13131/tcp":[{"HostIp":"127.0.0.1","HostPort":"49153"}]}}}]
			""";
		List<LaunchDocker.ContainerState> states = LaunchDocker.ParseInspect(json);
		ctx.AssertEqual(             1,                      states.Count, "Docker inspect: one container");
		ctx.AssertEqual("beast_demo_1",                    states[0].Name, "Docker inspect: the leading slash leaves the name");
		ctx.AssertEqual(      "demo_1", states[0].Labels["beast.session"], "Docker inspect: the session label is read");
		ctx.Assert(states[0].Running, "Docker inspect: running is read");
		ctx.AssertEqual("sha256:feed",     states[0].Image, "Docker inspect: the image id is read");
		ctx.AssertEqual(        49153, states[0].AgentPort, "Docker inspect: the published agent port is read");
	}

	// Podman: no slash on the name, null labels, and a stopped container with no published ports.
	private static void TestPodmanShape(TestContext ctx)
	{
		string json = """
			[{"Id":"def456","Name":"beast_other_2","Image":"feed","Config":{"Labels":null},
			  "State":{"Running":false},"NetworkSettings":{"Ports":{}}}]
			""";
		List<LaunchDocker.ContainerState> states = LaunchDocker.ParseInspect(json);
		ctx.AssertEqual(              1,           states.Count, "Podman inspect: one container");
		ctx.AssertEqual("beast_other_2",         states[0].Name, "Podman inspect: the name is read as is");
		ctx.AssertEqual(              0, states[0].Labels.Count, "Podman inspect: null labels read as none");
		ctx.Assert(!states[0].Running, "Podman inspect: stopped is read");
		ctx.AssertEqual(0, states[0].AgentPort, "Podman inspect: no published port reads as 0");
	}

	// A runtime that printed an error instead of JSON lists nothing.
	private static void TestNotJson(TestContext ctx)
	{
		ctx.AssertEqual(0, LaunchDocker.ParseInspect("Error: no such container: x\n").Count, "Inspect: an error message lists nothing");
		ctx.AssertEqual(0,                    LaunchDocker.ParseInspect(string.Empty).Count, "Inspect: empty output lists nothing");
	}

	// Read-only: lists the agents through the installed runtime; changes nothing. Skipped when none answers.
	private static void TestLiveList(TestContext ctx)
	{
		(int exitCode, _, _) = ContainerCli.Run(new List<string> { "version" });
		if (exitCode == 0)
		{
			List<LaunchDocker.AgentContainer> agents = LaunchDocker.ListAgents("beastagent");
			bool named = true;
			foreach (LaunchDocker.AgentContainer agent in agents)
			{
				named = named && agent.Id.Length > 0 && agent.Name.Length > 0;
				ctx.Log($"    {agent.Name}: session '{agent.SessionId}', {(agent.Running ? "running" : "stopped")}, {(agent.CurrentImage ? "current image" : "older image")}");
			}
			ctx.Assert(named, $"Live list through {ContainerCli.Program}: {agents.Count} agent containers, each with an id and a name");
		}
		else
		{
			ctx.Log($"    (skipped live list: {ContainerCli.Program} does not answer)");
		}
	}
}