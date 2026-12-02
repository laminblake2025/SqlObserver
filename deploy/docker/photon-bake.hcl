variable "SQLOBSERVER_BUILD_CA" {
  default = ""
}

group "default" {
  targets = ["server", "collector", "migrate", "mcp-gateway"]
}

target "settings" {
  context   = "."
  platforms = ["linux/amd64"]
  secret    = SQLOBSERVER_BUILD_CA == "" ? [] : [{ id = "build-ca", src = SQLOBSERVER_BUILD_CA }]
}

target "sdk" {
  inherits   = ["settings"]
  dockerfile = "deploy/docker/sdk.Dockerfile"
}

target "runtime" {
  inherits   = ["settings"]
  dockerfile = "deploy/docker/photon-runtime.Dockerfile"
  contexts   = { build-sdk = "target:sdk" }
}

target "application" {
  inherits = ["settings"]
  contexts = {
    build-sdk    = "target:sdk"
    runtime-base = "target:runtime"
  }
}

target "server" {
  inherits   = ["application"]
  dockerfile = "src/SqlObserver.Server/Dockerfile"
  target     = "server"
  contexts   = { server-runtime = "target:runtime" }
  tags       = ["sqlobserver/server:photon"]
}

target "migrate" {
  inherits   = ["application"]
  dockerfile = "src/SqlObserver.Server/Dockerfile"
  target     = "migrate"
  tags       = ["sqlobserver/migrate:photon"]
}

target "collector" {
  inherits   = ["application"]
  dockerfile = "src/SqlObserver.Collector/Dockerfile"
  target     = "collector"
  tags       = ["sqlobserver/collector:photon"]
}

target "mcp-gateway" {
  inherits   = ["application"]
  dockerfile = "src/SqlObserver.McpGateway/Dockerfile"
  target     = "gateway"
  tags       = ["sqlobserver/mcp-gateway:photon"]
}
