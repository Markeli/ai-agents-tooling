using System.Net;

namespace AgentSandbox.Tests;

/// <summary>Answers HTTP requests by method and path, in order per path, and records them; an unexpected request fails.</summary>
internal sealed class StubHttpHandler : HttpMessageHandler
{
	private readonly Dictionary<string, Queue<(HttpStatusCode Status, string Body)>> _responses = [];

	public List<(HttpMethod Method, string Uri, Dictionary<string, string> Headers, string Body)> Requests { get; } = [];

	public Exception? Failure { get; set; }

	/// <summary>Queues an answer to <c>&lt;method&gt; &lt;path&gt;</c>; the last one repeats.</summary>
	public StubHttpHandler Respond(string request, HttpStatusCode status, string body)
	{
		if (!_responses.TryGetValue(request, out var queue))
		{
			_responses[request] = queue = new Queue<(HttpStatusCode, string)>();
		}

		queue.Enqueue((status, body));
		return this;
	}

	protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
	{
		if (Failure is not null)
		{
			throw Failure;
		}

		Requests.Add((
			request.Method,
			request.RequestUri!.ToString(),
			request.Headers.ToDictionary(h => h.Key, h => string.Join(' ', h.Value)),
			request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken)));
		var key = $"{request.Method} {request.RequestUri!.AbsolutePath}";
		if (!_responses.TryGetValue(key, out var queue) || queue.Count == 0)
		{
			throw new InvalidOperationException($"unexpected request: {key}");
		}

		var (status, body) = queue.Count > 1 ? queue.Dequeue() : queue.Peek();
		return new HttpResponseMessage(status) { Content = new StringContent(body) };
	}
}

/// <summary>Answers questions from a script and records them.</summary>
internal sealed class FakePrompt(bool interactive = true, params string[] answers) : IPrompt
{
	private readonly Queue<string> _answers = new(answers);

	public bool IsInteractive => interactive;

	public List<string> Questions { get; } = [];

	public string Ask(string question) => Next(question);

	public string AskSecret(string question) => Next(question);

	public bool Confirm(string question) => Next(question).StartsWith('y');

	private string Next(string question)
	{
		Questions.Add(question);
		return _answers.Count > 0 ? _answers.Dequeue() : throw new InvalidOperationException($"unexpected question: {question}");
	}
}
