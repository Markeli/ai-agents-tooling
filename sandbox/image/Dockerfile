# The release tag says which template version this is; the digest makes it immutable, since Docker Hub tags can be
# re-pushed. Renovate bumps both (renovate.json); a new template brings a new Claude Code and rebuilds every layer.
FROM docker/sandbox-templates:claude-code-docker-0.10.0@sha256:4a94d9144a70df744fd9247e0c365a14cfb97024afab8db7597c8ba3e0637642

LABEL org.opencontainers.image.source="https://github.com/markeli/ai-agents-tooling" \
	org.opencontainers.image.description="Claude Code sandbox template for the markeli-agent bot"

# Several RUN steps below pipe curl into jq/sha256sum; pipefail makes an upstream failure fail the whole step
SHELL ["/bin/bash", "-o", "pipefail", "-c"]

# Every input is pinned; Renovate reads the "# renovate:" comments (custom managers in renovate.json).
# .NET SDK channels are a deliberate, manual choice; dotnet-install.sh takes the latest patch of each.
ARG DOTNET_CHANNELS="9.0 10.0 11.0"
# renovate: datasource=gitlab-releases depName=gitlab-org/cli
ARG GLAB_VERSION=1.135.0
# renovate: datasource=node-version depName=node versioning=node
ARG NODE_MAJOR=24
# renovate: datasource=github-releases depName=mikefarah/yq
ARG YQ_VERSION=4.54.3
# renovate: datasource=github-releases depName=getsops/sops
ARG SOPS_VERSION=3.13.3
# renovate: datasource=github-releases depName=rhysd/actionlint
ARG ACTIONLINT_VERSION=1.7.12
# renovate: datasource=github-releases depName=hadolint/hadolint
ARG HADOLINT_VERSION=2.15.1
# renovate: datasource=github-releases depName=hashicorp/terraform
ARG TERRAFORM_VERSION=1.17.3
# renovate: datasource=github-releases depName=backnotprop/plannotator
ARG PLANNOTATOR_VERSION=0.29.18
# renovate: datasource=nuget depName=csharp-ls
ARG CSHARP_LS_VERSION=0.28.0
# renovate: datasource=npm depName=typescript-language-server
ARG TS_LS_VERSION=6.1.0
# TypeScript 7 is the native compiler and ships no tsserver, which typescript-language-server needs
# renovate: datasource=npm depName=typescript
ARG TYPESCRIPT_VERSION=6.0.3
# renovate: datasource=npm depName=playwright
ARG PLAYWRIGHT_VERSION=1.65.2
# renovate: datasource=npm depName=pnpm
ARG PNPM_VERSION=12.26.0
# renovate: datasource=npm depName=yarn packageName=@yarnpkg/cli-dist
ARG YARN_VERSION=4.19.0
# renovate: datasource=pypi depName=ansible-core
ARG ANSIBLE_CORE_VERSION=2.22.1
# renovate: datasource=pypi depName=ansible-lint
ARG ANSIBLE_LINT_VERSION=26.11.1
# renovate: datasource=pypi depName=claude-agent-sdk
ARG CLAUDE_AGENT_SDK_VERSION=0.2.189
# renovate: datasource=git-refs depName=https://github.com/mattpocock/skills branch=main
ARG MATTPOCOCK_SKILLS_COMMIT=e4d08bbd9e963d9c2ffabefe892a6b2e7f3d1ed1
# renovate: datasource=git-refs depName=https://github.com/anthropics/claude-plugins-official branch=main
ARG CLAUDE_PLUGINS_OFFICIAL_COMMIT=e599fbcef8b361848e833ec5e3f5de10f450dac7
ARG BOT_NAME=markeli-agent
ARG BOT_EMAIL=markelow.dev+agent@gmail.com

# "root" is the meaningful name here, not a numeric id
# hadolint ignore=DL3066
USER root

# Base image ships Ubuntu's distro Node 22; swap in the NodeSource LTS build so node/npm track upstream directly.
# NodeSource publishes frequent patch releases; NODE_MAJOR above already pins the LTS line
# hadolint ignore=DL3008
RUN curl -fsSL "https://deb.nodesource.com/setup_${NODE_MAJOR}.x" -o /tmp/setup-node.sh \
	&& bash /tmp/setup-node.sh \
	&& apt-get install -y --no-install-recommends nodejs \
	&& rm -f /tmp/setup-node.sh \
	&& rm -rf /var/lib/apt/lists/*
# Suppresses corepack's interactive "download pnpm/yarn?" prompt; the agent user pre-activates both below
ENV COREPACK_ENABLE_DOWNLOAD_PROMPT=0
RUN corepack enable \
	&& npm install -g "typescript@${TYPESCRIPT_VERSION}" "typescript-language-server@${TS_LS_VERSION}" \
	&& npm cache clean --force

# Playwright with its headless Chromium for checking web pages: the browser lives outside any home directory so a
# project's own playwright of the same version finds it too, and NODE_PATH lets a one-off script require('playwright')
# without an npm install. libnss3-tools gives certutil for trust-proxy-ca.sh (see the SessionStart hook).
# The base image points global npm installs at NPM_CONFIG_PREFIX (/usr/local/share/npm-global).
ENV PLAYWRIGHT_BROWSERS_PATH=/opt/ms-playwright \
	NODE_PATH=${NPM_CONFIG_PREFIX}/lib/node_modules
# --with-deps installs the browser's distro libraries, unpinned like the apt packages below
# hadolint ignore=DL3008
RUN export DEBIAN_FRONTEND=noninteractive \
	&& npm install -g "playwright@${PLAYWRIGHT_VERSION}" \
	&& playwright install --with-deps --only-shell chromium \
	&& apt-get update \
	&& apt-get install -y --no-install-recommends libnss3-tools \
	&& chmod -R a+rX "${PLAYWRIGHT_BROWSERS_PATH}" \
	&& npm cache clean --force \
	&& rm -rf /var/lib/apt/lists/*

# Versions track whatever Ubuntu 26.04 ships; pinning would break on base image bumps
# hadolint ignore=DL3008
RUN export DEBIAN_FRONTEND=noninteractive \
	&& apt-get update \
	&& apt-get install -y --no-install-recommends \
		build-essential \
		shellcheck \
		shfmt \
		fd-find \
		tree \
		zip \
		sqlite3 \
		postgresql-client \
	&& ln -s /usr/bin/fdfind /usr/local/bin/fd \
	&& rm -rf /var/lib/apt/lists/*

RUN curl -fsSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh \
	&& for channel in ${DOTNET_CHANNELS}; do bash /tmp/dotnet-install.sh --channel "$channel" --install-dir /usr/share/dotnet || exit; done \
	&& ln -sf /usr/share/dotnet/dotnet /usr/local/bin/dotnet \
	&& rm /tmp/dotnet-install.sh
ENV DOTNET_ROOT=/usr/share/dotnet \
	DOTNET_CLI_TELEMETRY_OPTOUT=1 \
	DOTNET_NOLOGO=1

RUN arch=$(dpkg --print-architecture) \
	&& curl -fsSL "https://gitlab.com/gitlab-org/cli/-/releases/v${GLAB_VERSION}/downloads/glab_${GLAB_VERSION}_linux_${arch}.deb" -o /tmp/glab.deb \
	&& dpkg -i /tmp/glab.deb \
	&& rm /tmp/glab.deb

# yq: GitHub publishes a sha256 asset digest via the API, which sidesteps yq's own multi-hash checksums file format
RUN arch=$(dpkg --print-architecture) \
	&& asset="yq_linux_${arch}" \
	&& digest=$(curl -fsSL "https://api.github.com/repos/mikefarah/yq/releases/tags/v${YQ_VERSION}" \
		| jq -r --arg name "$asset" '.assets[] | select(.name == $name) | .digest' | sed 's/^sha256://') \
	&& [ -n "$digest" ] \
	&& curl -fsSL "https://github.com/mikefarah/yq/releases/download/v${YQ_VERSION}/${asset}" -o /usr/local/bin/yq \
	&& echo "${digest}  /usr/local/bin/yq" | sha256sum -c - \
	&& chmod +x /usr/local/bin/yq

# sops: encrypts new secrets for the age recipients of a repository's .sops.yaml; the sandbox holds no private key,
# so it can't decrypt. Checked against the release's checksums.txt
RUN arch=$(dpkg --print-architecture) \
	&& asset="sops-v${SOPS_VERSION}.linux.${arch}" \
	&& curl -fsSL "https://github.com/getsops/sops/releases/download/v${SOPS_VERSION}/sops-v${SOPS_VERSION}.checksums.txt" \
		-o /tmp/sops.checksums.txt \
	&& curl -fsSL "https://github.com/getsops/sops/releases/download/v${SOPS_VERSION}/${asset}" -o "/tmp/${asset}" \
	&& grep " ${asset}\$" /tmp/sops.checksums.txt | sed "s| ${asset}\$| /tmp/${asset}|" | sha256sum -c - \
	&& install -m 0755 "/tmp/${asset}" /usr/local/bin/sops \
	&& rm "/tmp/${asset}" /tmp/sops.checksums.txt

RUN arch=$(dpkg --print-architecture) \
	&& asset="actionlint_${ACTIONLINT_VERSION}_linux_${arch}.tar.gz" \
	&& digest=$(curl -fsSL "https://api.github.com/repos/rhysd/actionlint/releases/tags/v${ACTIONLINT_VERSION}" \
		| jq -r --arg name "$asset" '.assets[] | select(.name == $name) | .digest' | sed 's/^sha256://') \
	&& [ -n "$digest" ] \
	&& curl -fsSL "https://github.com/rhysd/actionlint/releases/download/v${ACTIONLINT_VERSION}/${asset}" -o /tmp/actionlint.tar.gz \
	&& echo "${digest}  /tmp/actionlint.tar.gz" | sha256sum -c - \
	&& tar -xzf /tmp/actionlint.tar.gz -C /usr/local/bin actionlint \
	&& rm /tmp/actionlint.tar.gz

# hadolint's release assets use the x86_64/arm64 arch names, unlike Debian's amd64/arm64
RUN arch=$(dpkg --print-architecture) \
	&& case "$arch" in \
		amd64) hadolint_arch=x86_64 ;; \
		arm64) hadolint_arch=arm64 ;; \
		*) echo "unsupported architecture: $arch" >&2; exit 1 ;; \
	esac \
	&& asset="hadolint-linux-${hadolint_arch}" \
	&& digest=$(curl -fsSL "https://api.github.com/repos/hadolint/hadolint/releases/tags/v${HADOLINT_VERSION}" \
		| jq -r --arg name "$asset" '.assets[] | select(.name == $name) | .digest' | sed 's/^sha256://') \
	&& [ -n "$digest" ] \
	&& curl -fsSL "https://github.com/hadolint/hadolint/releases/download/v${HADOLINT_VERSION}/${asset}" -o /usr/local/bin/hadolint \
	&& echo "${digest}  /usr/local/bin/hadolint" | sha256sum -c - \
	&& chmod +x /usr/local/bin/hadolint

# A subshell cd keeps this scoped to one command instead of changing WORKDIR for the rest of the file
# hadolint ignore=DL3003
RUN arch=$(dpkg --print-architecture) \
	&& asset="terraform_${TERRAFORM_VERSION}_linux_${arch}.zip" \
	&& curl -fsSL "https://releases.hashicorp.com/terraform/${TERRAFORM_VERSION}/${asset}" -o "/tmp/${asset}" \
	&& curl -fsSL "https://releases.hashicorp.com/terraform/${TERRAFORM_VERSION}/terraform_${TERRAFORM_VERSION}_SHA256SUMS" -o /tmp/terraform_SHA256SUMS \
	&& (cd /tmp && grep " ${asset}\$" terraform_SHA256SUMS | sha256sum -c -) \
	&& unzip -q -o "/tmp/${asset}" -d /usr/local/bin terraform \
	&& rm "/tmp/${asset}" /tmp/terraform_SHA256SUMS

# Plannotator release assets use x64/arm64, unlike Debian's amd64/arm64
RUN arch=$(dpkg --print-architecture) \
	&& case "$arch" in \
		amd64) plannotator_arch=x64 ;; \
		arm64) plannotator_arch=arm64 ;; \
		*) echo "unsupported architecture: $arch" >&2; exit 1 ;; \
	esac \
	&& asset="plannotator-linux-${plannotator_arch}" \
	&& digest=$(curl -fsSL "https://api.github.com/repos/backnotprop/plannotator/releases/tags/v${PLANNOTATOR_VERSION}" \
		| jq -r --arg name "$asset" '.assets[] | select(.name == $name) | .digest' | sed 's/^sha256://') \
	&& [ -n "$digest" ] \
	&& curl -fsSL "https://github.com/backnotprop/plannotator/releases/download/v${PLANNOTATOR_VERSION}/${asset}" \
		-o /usr/local/bin/plannotator \
	&& echo "${digest}  /usr/local/bin/plannotator" | sha256sum -c - \
	&& chmod +x /usr/local/bin/plannotator
# Remote mode listens on 0.0.0.0 at a fixed port that the kit publishes to the host. Sharing would hand plan content
# to share.plannotator.ai or a paste service, so it is off.
ENV PLANNOTATOR_REMOTE=1 \
	PLANNOTATOR_PORT=19432 \
	PLANNOTATOR_SHARE=disabled

# sbx copies the host user's git identity into ~/.gitconfig, so env vars pin the bot identity above any config file
ENV GIT_AUTHOR_NAME=${BOT_NAME} \
	GIT_AUTHOR_EMAIL=${BOT_EMAIL} \
	GIT_COMMITTER_NAME=${BOT_NAME} \
	GIT_COMMITTER_EMAIL=${BOT_EMAIL}

# Fetch over HTTPS stays anonymous (public repos, plugin marketplaces); pushes go over SSH with the forwarded bot key
RUN git config --system url."git@github.com:".pushInsteadOf "https://github.com/" \
	&& git config --system url."git@gitlab.com:".pushInsteadOf "https://gitlab.com/" \
	&& ssh-keyscan -t ed25519 github.com gitlab.com >> /etc/ssh/ssh_known_hosts

# Adds both co-author trailers to every commit, however it is made; each other hook chains to the repository's own
COPY git-hooks/ /etc/git-hooks/
RUN git config --system core.hooksPath /etc/git-hooks

# sbx mounts its shared skills store over ~/.claude/skills, so skills live in Claude Code's managed skills directory.
# grill-me only hands over to grilling, so both are needed; the commit pin makes the content immutable.
# Plannotator's slash commands are skills its install script would put in ~/.claude/skills. curl --create-dirs makes
# the directories 0750, including /etc/claude-code itself, so the agent user could not read them without the chmod.
RUN for skill in grill-me grilling; do \
		curl -fsSL --create-dirs -o "/etc/claude-code/.claude/skills/${skill}/SKILL.md" \
			"https://raw.githubusercontent.com/mattpocock/skills/${MATTPOCOCK_SKILLS_COMMIT}/skills/productivity/${skill}/SKILL.md"; \
	done \
	&& for skill in plannotator plannotator-annotate plannotator-last plannotator-review; do \
		curl -fsSL --create-dirs -o "/etc/claude-code/.claude/skills/${skill}/SKILL.md" \
			"https://raw.githubusercontent.com/backnotprop/plannotator/v${PLANNOTATOR_VERSION}/apps/skills/core/${skill}/SKILL.md"; \
	done \
	&& printf 'skills mattpocock\t%s\nskills plannotator\tv%s\n' "${MATTPOCOCK_SKILLS_COMMIT}" "${PLANNOTATOR_VERSION}" \
		> /etc/claude-code/skill-sources.tsv \
	&& chmod -R a+rX /etc/claude-code

# The repository's own skills, from the "skills" build context: skills/claude-code (docs/adr/0004). A named build
# context, not a stage, so hadolint can't see it
# hadolint ignore=DL3022
COPY --from=skills . /etc/claude-code/.claude/skills/
RUN ln -s /etc/claude-code/.claude/skills/watch-pr/watch-pr /usr/local/bin/watch-pr

# "agent" is the base image's fixed non-root account, not a numeric id
# hadolint ignore=DL3066
USER agent

# Keeps `dotnet tool install --global` tools on PATH for the agent
ENV PATH="/home/agent/.dotnet/tools:${PATH}"

# Pre-fetches pnpm/yarn into the agent's corepack cache; pnpm --version also triggers its one-time native binary
# download, so neither happens on the agent's first real use
RUN corepack prepare "pnpm@${PNPM_VERSION}" --activate \
	&& corepack prepare "yarn@${YARN_VERSION}" --activate \
	&& pnpm --version >/dev/null \
	&& yarn --version >/dev/null

RUN uv tool install "ansible-core==${ANSIBLE_CORE_VERSION}" \
	&& uv tool install "ansible-lint==${ANSIBLE_LINT_VERSION}"

# Since the .NET 11 SDK joined the image this step hung for hours on the GitHub runner (it was cached before, so it
# only ran once the layers above changed; not reproducible in a sandbox). The install now runs under the .NET 10 SDK
# (global.json in a scratch directory), as it did before, without the first-run work (dev certificate, workload
# update check), with a time limit and detailed output, so a hang fails the build in minutes and shows where it stopped.
# The SDK is chosen by the global.json of the current directory, hence the cd
# hadolint ignore=DL3003
RUN mkdir -p /tmp/csharp-ls \
	&& printf '{"sdk":{"version":"10.0.100","rollForward":"latestFeature"}}\n' > /tmp/csharp-ls/global.json \
	&& cd /tmp/csharp-ls \
	&& DOTNET_GENERATE_ASPNET_CERTIFICATE=false DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE=1 \
		timeout 600 dotnet tool install --global csharp-ls --version "${CSHARP_LS_VERSION}" --verbosity detailed \
	&& rm -rf /tmp/csharp-ls

# The plannotator repository is large enough to exceed the default 120 s clone timeout on a slow link.
# claude-plugins-official is pinned by checking out the commit in its clone before installing: "#<ref>" goes to
# git clone --branch, which takes no SHAs, the repository has no tags, and its name is reserved for the GitHub source.
# Plugins with an external source (superpowers, microsoft-docs) are pinned by sha in its marketplace.json. At runtime
# Claude Code's auto-update still replaces the clone with a snapshot (.gcs-sha) of the current marketplace.
RUN export CLAUDE_CODE_PLUGIN_GIT_TIMEOUT_MS=600000 \
	&& claude plugin marketplace add anthropics/claude-plugins-official \
	&& marketplace=$(jq -r '."claude-plugins-official".installLocation' "${HOME}/.claude/plugins/known_marketplaces.json") \
	&& git -C "$marketplace" fetch --quiet --depth 1 origin "${CLAUDE_PLUGINS_OFFICIAL_COMMIT}" \
	&& git -C "$marketplace" checkout --quiet "${CLAUDE_PLUGINS_OFFICIAL_COMMIT}" \
	&& for plugin in superpowers csharp-lsp typescript-lsp microsoft-docs security-guidance pr-review-toolkit; do \
		claude plugin install "${plugin}@claude-plugins-official" || exit; \
	done \
	&& claude plugin marketplace add "https://github.com/backnotprop/plannotator.git#v${PLANNOTATOR_VERSION}" \
	&& claude plugin install plannotator@plannotator

# security-guidance builds a venv with claude-agent-sdk on every SessionStart if it finds none, and the base image's
# Python has no ensurepip. Prebuilding it with uv outside ~/.claude (regenerated by sbx) makes that hook a no-op.
ENV SECURITY_WARNINGS_STATE_DIR=/home/agent/.local/state/security-guidance
RUN uv venv "${SECURITY_WARNINGS_STATE_DIR}/agent-sdk-venv" --python /usr/bin/python3 \
	&& uv pip install --python "${SECURITY_WARNINGS_STATE_DIR}/agent-sdk-venv/bin/python" \
		"claude-agent-sdk==${CLAUDE_AGENT_SDK_VERSION}"

# sbx regenerates ~/.claude/settings.json on every create; managed config under /etc/claude-code survives.
# Last on purpose: these files change most often, and COPY ignores USER, so they stay root-owned.
# statusline.sh is 755 in the repo, so it stays readable and executable by the agent user after the copy.
COPY managed-settings.json /etc/claude-code/managed-settings.json
COPY CLAUDE.md /etc/claude-code/CLAUDE.md
COPY AGENTS.md /etc/claude-code/AGENTS.md
COPY rules/ /etc/claude-code/rules/
COPY templates/ /etc/claude-code/templates/
COPY statusline.sh /etc/claude-code/statusline.sh
COPY inventory.sh /etc/claude-code/inventory.sh
COPY trust-proxy-ca.sh /etc/claude-code/trust-proxy-ca.sh
COPY watch-pr/ /etc/claude-code/watch-pr/

# Image identity, set by CI (see .github/scripts/sandbox-image-plan.sh) and read by the bot and agent-sandbox.
# Declared last so a new version rebuilds only this layer.
ARG IMAGE_VERSION=0.0.0+local
ARG IMAGE_TREE=unknown
ARG IMAGE_REVISION=unknown
# "root" is the meaningful name here, not a numeric id
# hadolint ignore=DL3066
USER root
RUN printf 'VERSION=%s\nTREE=%s\nREVISION=%s\n' "${IMAGE_VERSION}" "${IMAGE_TREE}" "${IMAGE_REVISION}" \
		> /etc/claude-code/image-release \
	&& chmod 0644 /etc/claude-code/image-release
# "agent" is the base image's fixed non-root account, not a numeric id
# hadolint ignore=DL3066
USER agent
