FROM golang:1.27.4-alpine@sha256:70bd7ddea8b6cbe5d6943cde279d6b67feb10cc924fb9100d1d8757c1575b280 AS build
WORKDIR /src
COPY src/SqlObserver.Connectivity/go.mod src/SqlObserver.Connectivity/go.sum ./
RUN --mount=type=secret,id=build-ca,mode=0444,target=/etc/ssl/certs/ca-certificates.crt go mod download && go mod verify
COPY src/SqlObserver.Connectivity/main.go .
RUN --network=none CGO_ENABLED=0 go build -trimpath -mod=readonly -buildvcs=false -ldflags=-buildid= -o /out/connector . \
    && mkdir -p /out/tmp

FROM scratch
COPY --from=build --chmod=0555 /out/connector /connector
COPY --from=build --chown=1654:1654 /out/tmp /tmp
USER 1654:1654
HEALTHCHECK --interval=15s --timeout=3s CMD ["/connector", "--healthcheck"]
ENTRYPOINT ["/connector"]
