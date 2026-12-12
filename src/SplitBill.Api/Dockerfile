# build context 是 repo 根目錄（見 docker-compose.yml）
FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src
COPY nuget.config ./
COPY src/SplitBill.Api/SplitBill.Api.csproj src/SplitBill.Api/
RUN dotnet restore src/SplitBill.Api/SplitBill.Api.csproj
COPY src/ src/
RUN dotnet publish src/SplitBill.Api/SplitBill.Api.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS runtime
WORKDIR /app
COPY --from=build /app ./
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "SplitBill.Api.dll"]
