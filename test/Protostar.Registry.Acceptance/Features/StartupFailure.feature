Feature: A registry that cannot start says so with its exit code
  As an operator whose registry did not start
  I want it to exit with a code of its own and the reason in its log
  So that I read a refusal as one, not as a crash in native code

  Left to itself, .NET aborts on an exception nothing catches: exit code 134, or 139 in the registry's image, where
  dotnet is PID 1 and ends on SIGSEGV after ignoring SIGABRT (registry#330). The registry runs here as an operator runs
  it, `dotnet Protostar.Registry.Api.dll`, a process of its own, checking its database and object store on first use so
  that nothing before the host starts needs them.

  Rule: an exception that stops startup ends the process with exit code 70 (EX_SOFTWARE), and its message and stack trace are logged once

    Scenario Outline: A setting that throws at startup
      When the registry is started as a process with "<setting>" set to "<value>"
      Then the process exits 70
      And its output says once "<message>", with the stack trace after it

      Examples:
        | setting                      | value         | message                                                                                            |
        | OriginSecret                 | its-own-value | Unhandled exception. System.InvalidOperationException: OriginSecret has no value of its own.     |
        | TelemetryRelay:QueueCapacity | 0             | Unhandled exception. Microsoft.Extensions.Options.OptionsValidationException: TelemetryRelay:MaxRequestBytes, RequestsPerMinute, QueueCapacity and ForwardTimeout must be positive. |

  Rule: a refusal the registry logs itself keeps its own exit code and message

    Scenario: An unknown Database:Migrate is refused
      When the registry is started as a process with "Database:Migrate" set to "nonsense"
      Then the process exits 1
      And its output says "it takes apply, validate or off. Refusing to start."
      And it says nothing of an unhandled exception
