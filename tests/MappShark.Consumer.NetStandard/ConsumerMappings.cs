namespace MappShark.Consumer.NetStandard
{
    public sealed class ConsumerSource
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public int? Quantity { get; set; }
    }

    public sealed class ConsumerDestination
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public int Quantity { get; set; }
    }

    public static class ConsumerMappings
    {
        public static ConsumerDestination Map(ConsumerSource source)
            => Mapper.Map<ConsumerSource, ConsumerDestination>(source);
    }
}
