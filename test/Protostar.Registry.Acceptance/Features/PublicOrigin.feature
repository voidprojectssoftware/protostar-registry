Feature: A registry with a configured public origin names itself by it, whatever a request claims
  As someone running the registry behind a proxy that connects from loopback, such as CloudFront and the Lambda Web Adapter
  I want one configured public origin for every URL the registry hands out
  So that a client cannot make it name another host by sending X-Forwarded-Host

  Forwarded headers are believed from loopback (registry#251). Without PublicOrigin, a request that reaches the registry
  from loopback can name the host and scheme it likes, and the issuer, the GitHub callback and the MCP metadata follow it.
  With PublicOrigin set, every request carries that origin before anything else runs, so they all name it. The registry
  runs on Kestrel here, so the requests come from a real loopback address, as the adapter's do.

  Scenario: With a public origin, a forged forwarded host from loopback changes nothing
    Given a running registry on Kestrel whose public origin is "https://registry.example.test"
    When requests from loopback claim the host "attacker.example" in X-Forwarded-Host
    Then the OpenID configuration names the issuer "https://registry.example.test/" and its endpoints under it
    And the MCP protected resource metadata names the resource "https://registry.example.test/mcp" and the issuer "https://registry.example.test/"
    And a browser starting sign-in is sent to GitHub with the callback "https://registry.example.test/signin-github"
    And the MCP endpoint refuses a request from the origin "https://attacker.example" as from another origin
    And the MCP endpoint lets a request from the origin "https://registry.example.test" through to sign-in

  Scenario: Without a public origin, the registry names the host a proxy on loopback forwarded, as before
    Given a running registry on Kestrel with no public origin
    When requests from loopback claim the host "proxy.example" in X-Forwarded-Host
    Then the OpenID configuration names the issuer "https://proxy.example/" and its endpoints under it
    And the MCP protected resource metadata names the resource "https://proxy.example/mcp" and the issuer "https://proxy.example/"
    And a browser starting sign-in is sent to GitHub with the callback "https://proxy.example/signin-github"
    And the MCP endpoint lets a request from the origin "https://proxy.example" through to sign-in
