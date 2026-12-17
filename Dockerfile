FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
ARG SERVICE
WORKDIR /src
COPY . .
RUN dotnet publish "$SERVICE/$SERVICE.csproj" -c Release -o /out
FROM mcr.microsoft.com/dotnet/aspnet:8.0
ARG SERVICE
ENV APP=$SERVICE
WORKDIR /app
COPY --from=build /out .
USER app
ENTRYPOINT ["sh","-c","exec dotnet \"$APP.dll\""]
