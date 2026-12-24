FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /source
# SDK版の下限を global.json で固定（CIと同じ条件。sdk:10.0 がこの版を満たさなければここで失敗する）。
COPY global.json ./
# Restore must see the Razor sources: the SDK derives implicit Blazor web assets
# during restore. Restoring the csproj alone omits framework JavaScript.
COPY src/Sem.Web/ src/Sem.Web/
COPY src/Sem.Hosting/ src/Sem.Hosting/
COPY src/Sem.Authentication/ src/Sem.Authentication/
COPY src/Sem.Storage/ src/Sem.Storage/
# 公開イメージは linux/amd64 だけ。全OS・全CPU向けのネイティブ（runtimes/ 約270MB）を入れず、linux-x64 だけにする
# （更新のたびにNASが取得するイメージが約4分の1になる）。
RUN dotnet restore src/Sem.Web/Sem.Web.csproj -r linux-x64
ARG SEM_COMMIT=""
ARG SEM_PUBLICATION_RUN=""
ARG SEM_PUBLICATION_ATTEMPT=""
RUN dotnet publish src/Sem.Web/Sem.Web.csproj -c Release --no-restore -r linux-x64 --self-contained false -o /out \
    -p:SemCommit="$SEM_COMMIT" -p:SemPublicationRun="$SEM_PUBLICATION_RUN" \
    -p:SemPublicationAttempt="$SEM_PUBLICATION_ATTEMPT"
FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /out/ ./
# Build-context/publish modes may be owner-only after archive extraction.
# Keep application files root-owned and readable (not writable) by app.
RUN chown -R root:app /app && chmod -R u=rwX,g=rX,o= /app \
    && mkdir -p /data/keys /backup && chown -R app:app /data /backup
ENV ASPNETCORE_HTTP_PORTS=8080
USER app
EXPOSE 8080
ENTRYPOINT ["dotnet", "Sem.Web.dll"]
