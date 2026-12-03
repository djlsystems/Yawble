// yawble-grok-auth: the placeholder auth provider for Grok in login mode (GrokAuthAnswer says what it prints).
return Yawble.GrokAuth.GrokAuthAnswer.Run(Environment.GetEnvironmentVariable, Console.Out, Console.Error);
