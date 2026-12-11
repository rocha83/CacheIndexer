using Rochas.Data.Specification.Interfaces;

namespace Rochas.CacheIndexer.Helpers
{
    /// <summary>
    /// Despachador de eventos de tópico/fila para um SGDB via
    /// <see cref="IPersistenceRepository{T}"/>.
    /// Herda o mapeamento do <see cref="DataDispatcher{T}"/>
    /// (Put→Add, Del→Remove, Clear/DeleteAll→NotSupported, virtual para upsert).
    /// Tipo dedicado para DI do worker de tópicos/filas.
    /// </summary>
    /// <typeparam name="T">Entidade persistida no slave.</typeparam>
    public class TopicDispatcher<T> : DataDispatcher<T> where T : class
    {
        public TopicDispatcher(IPersistenceRepository<T> repository)
            : base(repository)
        {
        }
    }
}
