extension radius

param environment string

@secure()
param dbPassword string

@secure()
param registryUsername string

@secure()
param registryPassword string

resource votingApp 'Radius.Core/applications@2025-08-01-preview' = {
  name: 'example-voting-app'
  properties: {
    environment: environment
  }
}

// Do not change this name. The deploy workflow configures the containerImages Recipe to read it.
resource registryCreds 'Radius.Security/secrets@2025-08-01-preview' = {
  name: 'radius-ghcr-registry-creds'
  properties: {
    environment: environment
    application: votingApp.id
    codeReference: '.radius/app.bicep'
    data: {
      username: {
        value: registryUsername
      }
      password: {
        value: registryPassword
      }
    }
  }
}

resource appSecrets 'Radius.Security/secrets@2025-08-01-preview' = {
  name: 'app-secrets'
  properties: {
    environment: environment
    application: votingApp.id
    codeReference: 'worker/Program.cs#L19'
    data: {
      dbPassword: {
        value: dbPassword
      }
    }
  }
}

resource db 'Radius.Data/postgreSqlDatabases@2025-08-01-preview' = {
  name: 'db'
  properties: {
    environment: environment
    application: votingApp.id
    codeReference: 'worker/Program.cs#L20'
    database: 'postgres'
    username: 'myadmin'
    password: dbPassword
  }
}

resource redis 'Radius.Data/redisCaches@2025-08-01-preview' = {
  name: 'redis'
  properties: {
    environment: environment
    application: votingApp.id
    codeReference: 'vote/app.py#L21'
  }
}

resource resultImage 'Radius.Compute/containerImages@2025-08-01-preview' = {
  name: 'result-image'
  properties: {
    environment: environment
    application: votingApp.id
    codeReference: 'result/Dockerfile#L1'
    build: {
      source: 'git::https://github.com/Reshrahim/example-voting-app.git//result?ref=264653da3a40ec8def8ee158ee90e113dbd49bbd'
      platforms: ['linux/amd64']
    }
  }
  dependsOn: [
    registryCreds
  ]
}

resource voteImage 'Radius.Compute/containerImages@2025-08-01-preview' = {
  name: 'vote-image'
  properties: {
    environment: environment
    application: votingApp.id
    codeReference: 'vote/Dockerfile#L23'
    build: {
      source: 'git::https://github.com/Reshrahim/example-voting-app.git//vote?ref=264653da3a40ec8def8ee158ee90e113dbd49bbd'
      platforms: ['linux/amd64']
    }
  }
  dependsOn: [
    registryCreds
  ]
}

resource workerImage 'Radius.Compute/containerImages@2025-08-01-preview' = {
  name: 'worker-image'
  properties: {
    environment: environment
    application: votingApp.id
    codeReference: 'worker/Dockerfile#L11'
    build: {
      source: 'git::https://github.com/Reshrahim/example-voting-app.git//worker?ref=264653da3a40ec8def8ee158ee90e113dbd49bbd'
      platforms: ['linux/amd64', 'linux/arm64']
    }
  }
  dependsOn: [
    registryCreds
  ]
}

resource resultContainer 'Radius.Compute/containers@2025-08-01-preview' = {
  name: 'result'
  properties: {
    environment: environment
    application: votingApp.id
    codeReference: 'result/server.js#L74'
    containers: {
      result: {
        image: resultImage.properties.imageReference
        env: {
          DB_HOST: { value: db.properties.host }
          DB_PORT: { value: string(db.properties.port) }
          DB_NAME: { value: db.properties.database }
          DB_USER: { value: db.properties.username }
          DB_PASSWORD: {
            valueFrom: {
              secretKeyRef: {
                secretName: appSecrets.name
                key: 'dbPassword'
              }
            }
          }
          DB_SSL_ROOT_CERT: { value: '/etc/ssl/rds/db/ca.pem' }
        }
        ports: {
          web: {
            containerPort: 80
          }
        }
        volumeMounts: [
          {
            volumeName: 'dbCa'
            mountPath: '/etc/ssl/rds/db'
          }
        ]
      }
    }
    volumes: {
      dbCa: {
        secretName: '${length(db.name) <= 43 && db.name == toLower(db.name) ? db.name : '${toLower(take(db.name, 29))}-${uniqueString(db.name)}'}-postgresql-rds-ca'
      }
    }
  }
}

resource voteContainer 'Radius.Compute/containers@2025-08-01-preview' = {
  name: 'vote'
  properties: {
    environment: environment
    application: votingApp.id
    codeReference: 'vote/app.py#L51'
    containers: {
      vote: {
        image: voteImage.properties.imageReference
        env: {
          REDIS_HOST: { value: redis.properties.host }
          REDIS_PORT: { value: string(redis.properties.port) }
          REDIS_TLS: { value: 'true' }
        }
        ports: {
          web: {
            containerPort: 80
          }
        }
      }
    }
  }
}

resource workerContainer 'Radius.Compute/containers@2025-08-01-preview' = {
  name: 'worker'
  properties: {
    environment: environment
    application: votingApp.id
    codeReference: 'worker/Program.cs#L15'
    containers: {
      worker: {
        image: workerImage.properties.imageReference
        env: {
          DB_HOST: { value: db.properties.host }
          DB_PORT: { value: string(db.properties.port) }
          DB_NAME: { value: db.properties.database }
          DB_USER: { value: db.properties.username }
          DB_PASSWORD: {
            valueFrom: {
              secretKeyRef: {
                secretName: appSecrets.name
                key: 'dbPassword'
              }
            }
          }
          DB_SSL_ROOT_CERT: { value: '/etc/ssl/rds/db/ca.pem' }
          REDIS_HOST: { value: redis.properties.host }
          REDIS_PORT: { value: string(redis.properties.port) }
          REDIS_TLS: { value: 'true' }
        }
        volumeMounts: [
          {
            volumeName: 'dbCa'
            mountPath: '/etc/ssl/rds/db'
          }
        ]
      }
    }
    volumes: {
      dbCa: {
        secretName: '${length(db.name) <= 43 && db.name == toLower(db.name) ? db.name : '${toLower(take(db.name, 29))}-${uniqueString(db.name)}'}-postgresql-rds-ca'
      }
    }
  }
}
