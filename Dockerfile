FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /source
COPY src/Exchange.Domain/ src/Exchange.Domain/
COPY src/Exchange.Service/ src/Exchange.Service/
RUN dotnet publish src/Exchange.Service -c Release -o /app
FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_URLS=http://+:8080
USER app
ENTRYPOINT ["dotnet", "Exchange.Service.dll"]
