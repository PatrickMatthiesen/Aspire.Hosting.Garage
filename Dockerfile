FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:11.0.101 AS build
WORKDIR /src/Provisioner
COPY src/Shared/GarageBucketName.cs ../Shared/
COPY src/Provisioner/ ./
RUN dotnet publish GarageProvisioner.csproj -c Release -p:UseAppHost=false -o /out
FROM mcr.microsoft.com/dotnet/runtime:11.0.1
WORKDIR /app
COPY --from=build /out ./
USER $APP_UID
ENTRYPOINT ["dotnet", "GarageProvisioner.dll"]
