using System;

namespace Rochas.CacheIndexer.Helpers
{
    /// <summary>
    /// Configuração de tópicos e filas (Garnet/Redis), no mesmo espírito do
    /// <see cref="CacheIndexerConfig"/>: POCO simples com defaults sensatos.
    /// </summary>
    public class TopicQueueConfig
    {
        /// <summary>Connection string Garnet ou Redis. Vazio = só L1 local.</summary>
        public string ConnectionString { get; set; }

        /// <summary>Prefixo aplicado a tópicos e filas no servidor.</summary>
        public string InstanceName { get; set; } = "cache:";

        /// <summary>Capacidade default dos canais de assinatura.</summary>
        public int Capacity { get; set; } = 1000;

        /// <summary>Expiração default de itens de fila no servidor.</summary>
        public TimeSpan? DefaultExpiration { get; set; }
    }
}
