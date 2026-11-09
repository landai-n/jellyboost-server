# syntax=docker/dockerfile:1.7-labs
#
# Jellyboost server image. Runtime layout mirrors the official jellyfin/jellyfin image
# (github.com/jellyfin/jellyfin-packaging, docker/Dockerfile @ v10.11.11-202606061137): the server is
# published self-contained (no separate .NET runtime in the final image) onto debian:trixie-slim.
#
# Build (from the server/ directory, with jellyboost-web checked out next to it):
#   docker buildx build --platform linux/amd64 -f jellyboost/Dockerfile --build-context web=../web \
#       --build-arg JELLYFIN_VERSION=10.11.11 -t jellyboost-server:dev --load .
#
# The `web` build context is REQUIRED: it must point at the jellyboost-web source tree
# (CI checks out landai-n/jellyboost-web at the ref pinned in jellyboost/web.ref).
# Linux/amd64 only: ALWAYS pass --platform linux/amd64 (the runtime stage follows the target platform and
# installs amd64-only Intel .debs). The web and server build stages run on the builder's native platform
# ($BUILDPLATFORM); the web output is platform-independent and the server is cross-published for linux-x64.

ARG DOTNET_VERSION=9.0
ARG NODEJS_VERSION=22
ARG OS_VERSION=trixie
ARG FFMPEG_PACKAGE=jellyfin-ffmpeg7

# Preview trailers (src/Jellyboost.Trailers): yt-dlp, and the JavaScript runtime it needs for YouTube.
# The server keeps an updated copy of yt-dlp in its data folder; this one is the starting point.
ARG YTDLP_VERSION=2026.10.26
ARG YTDLP_SHA256=767ba9dce7052aa196f8b12652f433d76de128ba168966fa84b6394d5e6c6795
ARG DENO_VERSION=2.9.8
ARG DENO_SHA256=e890975bc2549807bbcc0b584ffafda72cc7c93349dd99c80483dd784f6c4609

# https://github.com/intel/compute-runtime/releases (versions as pinned by jellyfin-packaging for 10.11.11)
ARG GMMLIB_VER=22.10.0
# >= Gen12 graphics (current)
ARG IGC2_VER=2.34.4
ARG IGC2_BUILD=21428
ARG NEO_VER=26.18.38308.1
# <= Gen11 graphics (legacy)
ARG IGC1_LEGACY_VER=1.0.17537.24
ARG NEO_LEGACY_VER=24.35.30872.36

#
# (a) Web client, from the additional build context "web"
#
FROM --platform=$BUILDPLATFORM node:${NODEJS_VERSION} AS web-build
ARG JELLYFIN_VERSION
ENV JELLYFIN_VERSION=${JELLYFIN_VERSION}
WORKDIR /src
# dependencies first, so a source-only change reuses the npm ci layer from the build cache
COPY --from=web package.json package-lock.json ./
RUN npm ci --no-audit --unsafe-perm
COPY --from=web . .
RUN npm run build:production \
 && mv dist /web

#
# (b) Server
#
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:${DOTNET_VERSION} AS server-build
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1
# packages live in the restore layer (not a cache mount, which the CI layer cache does not keep)
ENV NUGET_PACKAGES=/nuget
WORKDIR /src
# project files first, so a source-only change reuses the restore layer from the build cache
COPY --parents global.json nuget.config Directory.Build.props Directory.Packages.props stylecop.json **/*.csproj ./
RUN dotnet restore Jellyfin.Server --runtime linux-x64 -p:SelfContained=true
COPY . .
RUN dotnet publish Jellyfin.Server \
      --no-restore \
      --configuration Release \
      --runtime linux-x64 \
      --self-contained true \
      --output /server \
      -p:DebugSymbols=false -p:DebugType=none

#
# (b2) yt-dlp and deno for the preview trailers, checked against their published checksums
#
FROM debian:${OS_VERSION}-slim AS trailer-tools
ARG YTDLP_VERSION
ARG YTDLP_SHA256
ARG DENO_VERSION
ARG DENO_SHA256
RUN apt-get update \
 && apt-get install --no-install-recommends --no-install-suggests --yes ca-certificates curl unzip \
 && curl -fsSL --retry 6 --retry-all-errors --retry-delay 10 -o /yt-dlp \
         https://github.com/yt-dlp/yt-dlp/releases/download/${YTDLP_VERSION}/yt-dlp_linux \
 && echo "${YTDLP_SHA256}  /yt-dlp" | sha256sum -c - \
 && curl -fsSL --retry 6 --retry-all-errors --retry-delay 10 -o /deno.zip \
         https://github.com/denoland/deno/releases/download/v${DENO_VERSION}/deno-x86_64-unknown-linux-gnu.zip \
 && echo "${DENO_SHA256}  /deno.zip" | sha256sum -c - \
 && unzip -q /deno.zip -d / \
 && chmod 755 /yt-dlp /deno

#
# (c) Runtime
#
FROM debian:${OS_VERSION}-slim AS runtime

ARG OS_VERSION
ARG FFMPEG_PACKAGE
ARG GMMLIB_VER
ARG IGC2_VER
ARG IGC2_BUILD
ARG NEO_VER
ARG IGC1_LEGACY_VER
ARG NEO_LEGACY_VER

ENV HEALTHCHECK_URL=http://localhost:8096/health

ENV DEBIAN_FRONTEND="noninteractive" \
    LC_ALL="en_US.UTF-8" \
    LANG="en_US.UTF-8" \
    LANGUAGE="en_US:en" \
    JELLYFIN_DATA_DIR="/config" \
    JELLYFIN_CACHE_DIR="/cache" \
    JELLYFIN_CONFIG_DIR="/config/config" \
    JELLYFIN_LOG_DIR="/config/log" \
    JELLYFIN_WEB_DIR="/jellyfin/jellyfin-web" \
    JELLYFIN_FFMPEG="/usr/lib/jellyfin-ffmpeg/ffmpeg"

# required for fontconfig cache
ENV XDG_CACHE_HOME=${JELLYFIN_CACHE_DIR}

# https://github.com/dlemstra/Magick.NET/issues/707#issuecomment-785351620
ENV MALLOC_TRIM_THRESHOLD_=131072

ENV NVIDIA_VISIBLE_DEVICES="all"
ENV NVIDIA_DRIVER_CAPABILITIES="compute,video,utility"

# Jellyfin apt repository
RUN apt-get update \
 && apt-get install --no-install-recommends --no-install-suggests --yes \
    ca-certificates \
    gnupg \
    curl \
 && mkdir -p /etc/apt/keyrings \
 && curl -fsSL https://repo.jellyfin.org/jellyfin_team.gpg.key \
  | gpg --dearmor -o /etc/apt/keyrings/jellyfin.gpg \
 && printf '%s\n' \
    'Types: deb' \
    'URIs: https://repo.jellyfin.org/debian' \
    "Suites: ${OS_VERSION}" \
    'Components: main' \
    'Architectures: amd64' \
    'Signed-By: /etc/apt/keyrings/jellyfin.gpg' \
    > /etc/apt/sources.list.d/jellyfin.sources

# jellyfin-ffmpeg (bundles the VAAPI/QSV userspace drivers) and runtime libraries
RUN apt-get update \
 && apt-get install --no-install-recommends --no-install-suggests --yes \
    ${FFMPEG_PACKAGE} \
    openssl \
    locales \
    libicu76 \
    libfontconfig1 \
    libfreetype6 \
    libjemalloc2 \
    libdrm2 \
 && sed -i -e 's/# en_US.UTF-8 UTF-8/en_US.UTF-8 UTF-8/' /etc/locale.gen && locale-gen \
 && apt-get remove gnupg apt-transport-https --yes \
 && apt-get clean autoclean --yes \
 && apt-get autoremove --yes \
 && rm -rf /var/cache/apt/archives* /var/lib/apt/lists/*

# Intel OpenCL tone mapping dependencies (NEO / IGC), as in the official image. Downloaded with the workflow's GitHub
# token when the build gets one (secret github_token): GitHub throttles anonymous release downloads, which failed whole
# builds with 503/504. Retried on transient errors either way; a local build without the secret downloads anonymously.
RUN --mount=type=secret,id=github_token \
    mkdir intel-compute-runtime \
 && cd intel-compute-runtime \
 && auth="" && if [ -s /run/secrets/github_token ]; then auth="Authorization: Bearer $(cat /run/secrets/github_token)"; fi \
 && curl -fsSL --retry 6 --retry-all-errors --retry-delay 10 ${auth:+-H "$auth"} \
         -O https://github.com/intel/compute-runtime/releases/download/${NEO_VER}/libigdgmm12_${GMMLIB_VER}_amd64.deb \
         -O https://github.com/intel/intel-graphics-compiler/releases/download/v${IGC2_VER}/intel-igc-core-2_${IGC2_VER}+${IGC2_BUILD}_amd64.deb \
         -O https://github.com/intel/intel-graphics-compiler/releases/download/v${IGC2_VER}/intel-igc-opencl-2_${IGC2_VER}+${IGC2_BUILD}_amd64.deb \
         -O https://github.com/intel/compute-runtime/releases/download/${NEO_VER}/intel-opencl-icd_${NEO_VER}-0_amd64.deb \
         -O https://github.com/intel/intel-graphics-compiler/releases/download/igc-${IGC1_LEGACY_VER}/intel-igc-core_${IGC1_LEGACY_VER}_amd64.deb \
         -O https://github.com/intel/intel-graphics-compiler/releases/download/igc-${IGC1_LEGACY_VER}/intel-igc-opencl_${IGC1_LEGACY_VER}_amd64.deb \
         -O https://github.com/intel/compute-runtime/releases/download/${NEO_LEGACY_VER}/intel-opencl-icd-legacy1_${NEO_LEGACY_VER}_amd64.deb \
 && apt-get update \
 && apt-get install --no-install-recommends --no-install-suggests -f -y ./*.deb \
 && cd .. \
 && rm -rf intel-compute-runtime \
 && apt-get clean autoclean --yes \
 && apt-get autoremove --yes \
 && rm -rf /var/cache/apt/archives* /var/lib/apt/lists/*

# Fonts for east asian languages rendering
RUN apt-get update --yes \
 && apt-get install --no-install-recommends --no-install-suggests --yes \
        fonts-wqy-zenhei \
        fonts-wqy-microhei \
        fonts-arphic-ukai \
        fonts-arphic-uming \
        fonts-noto-cjk \
        fonts-ipafont-mincho \
        fonts-ipafont-gothic \
        fonts-unfonts-core \
 && apt-get clean autoclean --yes \
 && apt-get autoremove --yes \
 && rm -rf /var/cache/apt/archives* /var/lib/apt/lists/*

# jemalloc: link the library to a stable path
RUN mkdir -p /usr/lib/jellyfin \
 && ln -s /usr/lib/x86_64-linux-gnu/libjemalloc.so.2 /usr/lib/jellyfin/libjemalloc.so.2
ENV LD_PRELOAD=/usr/lib/jellyfin/libjemalloc.so.2

RUN mkdir -p ${JELLYFIN_DATA_DIR} ${JELLYFIN_CACHE_DIR} /media \
 && chmod 777 ${JELLYFIN_DATA_DIR} ${JELLYFIN_CACHE_DIR} /media

COPY --from=trailer-tools /yt-dlp /deno /usr/local/bin/
COPY --from=server-build /server /jellyfin
COPY --from=web-build /web /jellyfin/jellyfin-web

ARG JELLYFIN_VERSION
LABEL "org.opencontainers.image.title"="Jellyboost"
LABEL "org.opencontainers.image.description"="Jellyboost: private Jellyfin fork"
LABEL "org.opencontainers.image.version"="${JELLYFIN_VERSION}"

EXPOSE 8096
VOLUME ${JELLYFIN_DATA_DIR} ${JELLYFIN_CACHE_DIR}
ENTRYPOINT ["/jellyfin/jellyfin"]

HEALTHCHECK --interval=30s --timeout=30s --start-period=10s --retries=3 \
     CMD curl --noproxy 'localhost' -Lk -fsS "${HEALTHCHECK_URL}" || exit 1
